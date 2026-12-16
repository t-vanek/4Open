using System.Collections.Concurrent;
using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core.Net;

namespace FourOpen.Orchestrator.Core.Control;

public sealed record GameRoute(byte Group, uint? ServiceId, string Kind, Guid Link);
public sealed record FoundItem(ushort Id, byte State, string Name);
public sealed record WorldResult(uint WorldId, string Outcome, FoundItem[] Items);

public sealed partial class ControlService
{
    // All topology reads and enqueue operations run on the control batch. Waiters never block it.
    private sealed record Pending(PacketConnection Link, TaskCompletionSource<WorldResult> Result, uint WorldId, ushort? ExactItemId);
    private readonly ConcurrentDictionary<uint, Pending> _searches = new();
    private uint _searchSequence;

    public byte[] GameGroups() => State.Groups.Keys.Concat(State.Services.Values.Select(s => s.Group.GroupId))
        .Where(g => g != 0).Distinct().Order().ToArray();

    public GameRoute[] ResolveAnnouncements(IEnumerable<byte> groups)
    {
        var routes = new List<GameRoute>();
        foreach (byte group in groups)
        {
            var peers = State.Connected.Where(s => s.Group.GroupId == group).OrderBy(s => s.Id).ToArray();
            bool relay = peers.Any(s => s.IsRelay);
            var targets = peers.Where(s => relay ? s.IsRelay : s.IsMap).ToArray();
            if (targets.Length == 0) routes.Add(new(group, null, "Unavailable", Guid.Empty));
            foreach (var s in targets)
                routes.Add(new(group, s.Id, relay ? "Relay" : "Map", s.Conn!.Conn.LinkId));
        }
        return routes.ToArray();
    }

    public Task<PacketWriteOutcome>[]? SendAnnouncements(GameRoute[] reviewed, byte[] groups, string text, CancellationToken token, Func<bool> stillAllowed)
    {
        if (!reviewed.SequenceEqual(ResolveAnnouncements(groups))) return null;
        var packet = BuildAnnouncement(text);
        return reviewed.Select(route => route.ServiceId is { } id
            ? State.Services[id].Conn!.Conn.WriteTracked(packet, token, stillAllowed)
            : Task.FromResult(PacketWriteOutcome.NotSent)).ToArray();
    }

    public Task<WorldResult>[] SearchWorlds(byte group, ushort item, string name, CancellationToken token)
    {
        var worlds = State.Services.Values.Where(s => s.IsWorld && s.Group.GroupId == group).OrderBy(s => s.Id).ToArray();
        if (worlds.Length > 32 || _searches.Count + worlds.Length > 128) throw new InvalidOperationException("Search capacity reached.");
        return worlds.Select(s => s.Conn == null
            ? Task.FromResult(new WorldResult(s.Id, "Unavailable", []))
            : Search(s.Conn.Conn, s.Id, item, name, token)).ToArray();
    }

    private async Task<WorldResult> Search(PacketConnection link, uint world, ushort item, string name, CancellationToken token)
    {
        // V2 has no manager listener. The World handler echoes this DWORD unchanged.
        uint key = checked(++_searchSequence);
        var pending = new Pending(link, new(TaskCreationOptions.RunContinuationsAsynchronously), world,
            name.Length == 0 && item != 0 ? item : null);
        if (!_searches.TryAdd(key, pending)) throw new InvalidOperationException("Duplicate World query.");
        try
        {
            var request = new PacketWriter(Msg.CT_ITEMFIND_REQ).WriteUInt32(key).WriteUInt16(item).WriteString(name);
            var outcome = await link.WriteTracked(request.ToArray(), token).WaitAsync(token);
            if (outcome != PacketWriteOutcome.Sent) return new(world, "Unavailable", []);
            return await pending.Result.Task.WaitAsync(token);
        }
        catch (OperationCanceledException) { return new(world, "Timeout", []); }
        finally { _searches.TryRemove(key, out _); }
    }

    private void CancelSearches(PacketConnection link)
    {
        foreach (var p in _searches.Values.Where(p => p.Link == link))
            p.Result.TrySetResult(new(p.WorldId, "Disconnected", []));
    }

    private bool TryCompleteSearch(ServerSession source, byte[] packet)
    {
        if (_searchSequence == 0) return false; // Preserve v1 reply routing in the standalone server.
        var reader = new PacketReader(packet);
        if (reader.Remaining < 6) return true;
        ushort count = reader.ReadUInt16();
        uint id = reader.ReadUInt32();
        if (!_searches.TryGetValue(id, out var query) || query.Link != source.Conn ||
            source.Service?.Conn != source || !source.Service.IsWorld || source.Service.Id != query.WorldId) return true;
        WorldResult Parse()
        {
            if (count > 2048) return new(query.WorldId, "TooManyItems", []);
            var items = new List<FoundItem>(count);
            for (int i = 0; i < count; i++)
            {
                if (reader.Remaining < 7) return new(query.WorldId, "Malformed", []);
                ushort item = reader.ReadUInt16();
                byte state = reader.ReadByte();
                if (!reader.TryReadString(out var name) || name.Any(char.IsControl))
                    return new(query.WorldId, "Malformed", []);
                // World uses "name LIKE @name OR id = @id". An ID-only request also matches every unnamed row.
                if (query.ExactItemId is not { } exact || item == exact)
                    items.Add(new(item, state, name));
            }
            if (reader.Remaining != 0) return new(query.WorldId, "Malformed", []);
            // Legacy World returns the same zero-row ACK when its database is unavailable.
            return new(query.WorldId, items.Count == 0 ? "EmptyUnverified" : "Found", items.ToArray());
        }
        query.Result.TrySetResult(Parse());
        return true;
    }
}
