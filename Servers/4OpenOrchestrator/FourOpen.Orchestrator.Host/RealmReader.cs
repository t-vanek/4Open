using System.Data;
using Microsoft.Data.SqlClient;

namespace FourOpen.Orchestrator.Host;

// Only the authenticated session selects a database scope. The client supplies a group number.
internal static class RealmReader
{
    internal static bool Visible(Snapshot? view, byte[]? allowed, byte group) =>
        group != 0 && (allowed == null || allowed.Contains(group)) &&
        view?.Services.Any(s => s.GroupId == group && s.TypeId == Protocol.Proto.SVRGRP_WORLDSVR) == true;

    internal static async Task<RealmDirectory> Read(IConfiguration config, Guid? node, byte group,
        ILogger log, CancellationToken token)
    {
        var scope = "Realms:" + (node?.ToString("D") ?? "Local");
        var at = DateTimeOffset.UtcNow;
        string? name = null;
        List<RealmChannel> channels = [];
        List<RealmMap> maps = [];
        async Task<DirectoryState> Query(string? connection, string sql, Func<SqlDataReader, CancellationToken, Task> read)
        {
            if (string.IsNullOrWhiteSpace(connection)) return DirectoryState.NotConfigured;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(3));
                await using var db = new SqlConnection(connection);
                await db.OpenAsync(limit.Token);
                await using var command = new SqlCommand(sql, db) { CommandTimeout = 2 };
                command.Parameters.Add("@group", SqlDbType.TinyInt).Value = group;
                await using var rows = await command.ExecuteReaderAsync(limit.Token);
                await read(rows, limit.Token);
                return DirectoryState.Current;
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is SqlException or InvalidOperationException
                or OperationCanceledException or ArgumentException or InvalidCastException or OverflowException or InvalidDataException)
            {
                log.LogWarning("Cannot read realm {Group} in {Scope} ({Error}).", group, scope, ex.GetType().Name);
                return DirectoryState.Unavailable;
            }
        }

        var channelState = await Query(config[scope + ":Global"] ??
            (node == null ? config["Control:Db:GlobalConnectionString"] : null), """
            SELECT szName FROM dbo.TGROUP WHERE bGroupID = @group;
            SELECT c.bChannel, c.szNAME, c.bStatus, c.wFull, c.wBusy, COUNT(u.dwKEY)
            FROM dbo.TCHANNEL c LEFT JOIN dbo.TCURRENTUSER u
              ON c.bGroupID = u.bGroupID AND c.bChannel = u.bChannel
            WHERE c.bGroupID = @group AND c.bStatus <> 0
            GROUP BY c.bChannel, c.szNAME, c.bStatus, c.wFull, c.wBusy ORDER BY c.bChannel;
            """, async (rows, ct) =>
        {
            if (!await rows.ReadAsync(ct)) throw new InvalidDataException();
            name = rows.GetString(0).Trim();
            if (await rows.ReadAsync(ct) || !await rows.NextResultAsync(ct)) throw new InvalidDataException();
            var seen = new HashSet<byte>();
            while (await rows.ReadAsync(ct))
            {
                var id = rows.GetByte(0);
                if (!seen.Add(id)) throw new InvalidDataException();
                channels.Add(new(id, rows.GetString(1).Trim(), rows.GetByte(2),
                    unchecked((ushort)Convert.ToInt32(rows[3])), unchecked((ushort)Convert.ToInt32(rows[4])), rows.GetInt32(5)));
            }
        });
        var mapState = await Query(config[$"{scope}:Games:{group}"], """
            SELECT DISTINCT TOP (4097) wMapID, bServerID, bChannel FROM dbo.TMAPCHART
            WHERE bGroupID = @group ORDER BY wMapID, bServerID, bChannel;
            """, async (rows, ct) =>
        {
            while (await rows.ReadAsync(ct))
            {
                if (maps.Count >= 4096) throw new InvalidDataException();
                maps.Add(new(unchecked((ushort)rows.GetInt16(0)), rows.GetByte(1), rows.GetByte(2)));
            }
        });
        return new(group, channelState == DirectoryState.Current ? name : null, at,
            channelState, channelState == DirectoryState.Current ? channels.ToArray() : [],
            mapState, mapState == DirectoryState.Current ? maps.ToArray() : []);
    }
}
