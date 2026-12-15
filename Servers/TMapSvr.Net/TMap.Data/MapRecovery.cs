using System.Data;
using Microsoft.Data.SqlClient;

namespace TMap.Data;

public sealed partial class GameDatabase
{
    // Only the SHA-256 digest crosses the database boundary. The original login and
    // character checks in MapEntryStore still run after successful consumption.
    public async Task<bool> MapProofAsync(MapEntry entry, byte server, string peer, byte[] digest, bool consume)
    {
        if (string.IsNullOrEmpty(_globalCs) || digest.Length != 32 || peer.Length == 0) return false;
        await using var connection = new SqlConnection(_globalCs);
        await connection.OpenAsync();
        await using var cmd = new SqlCommand("dbo.TMapProof", connection) { CommandType = CommandType.StoredProcedure };
        var result = cmd.Parameters.Add("@result", SqlDbType.Int);
        result.Direction = ParameterDirection.ReturnValue;
        cmd.Parameters.Add("@user", SqlDbType.Int).Value = unchecked((int)entry.UserId);
        cmd.Parameters.Add("@char", SqlDbType.Int).Value = unchecked((int)entry.CharId);
        cmd.Parameters.Add("@key", SqlDbType.Int).Value = unchecked((int)entry.Key);
        cmd.Parameters.Add("@groupId", SqlDbType.TinyInt).Value = entry.GroupId;
        cmd.Parameters.Add("@server", SqlDbType.TinyInt).Value = server;
        cmd.Parameters.Add("@channel", SqlDbType.TinyInt).Value = entry.Channel;
        cmd.Parameters.Add("@peer", SqlDbType.VarChar, 48).Value = peer;
        cmd.Parameters.Add("@proof", SqlDbType.Binary, 32).Value = digest;
        cmd.Parameters.Add("@consume", SqlDbType.Bit).Value = consume;
        await cmd.ExecuteNonQueryAsync();
        return result.Value is 0;
    }
}
