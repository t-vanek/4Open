using FourOpen.Game;
using FourOpen.Game.Population;
using FourOpen.Game.Runtime;
using TMap.Protocol;
using TMap.Server.Map;
using TMap.Server.Net;

namespace TMap.Server;

/// <summary>Single local owner of a legacy map service. Sessions, world traffic and the original
/// one-second map tick enter through this writer. No reader of the legacy channel runs alongside it.</summary>
internal sealed class MapRegion : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private readonly MapService _service;
    private readonly CancellationToken _stopping;
    private readonly MapPopulation[] _reports;
    private readonly IDisposable _timer;
    private readonly ILogger? _log;
    internal RegionLoop Loop { get; }

    internal MapRegion(RegionRuntime host, RegionKey key, MapService service, CancellationToken stopping,
        MapPopulation[] reports, ILogger? log = null)
    {
        _service = service;
        _stopping = stopping;
        _reports = reports;
        _log = log;
        Loop = service.State.ClaimRegion(host, key);
        _timer = Loop.Schedule(Interval, TickAsync, Interval);
    }

    internal static MapRegion ForServer(RegionRuntime host, MapServerOptions options, MapService service,
        CancellationToken stopping, ILogger log)
    {
        // The legacy deployment shares registries across all maps. The key denotes the
        // compatibility writer only. Population has an explicit per-map/channel scope below.
        var key = new RegionKey(new EntitySpace(0, 0, GroupId: options.GroupId), $"map-{options.ServerId}");
        var assignment = new RegionAssignment(key.Name, $"local-{options.GroupId}-{options.ServerId}", key.Generation);
        var reports = new List<MapPopulation>();
        foreach (byte channel in options.Channels)
        foreach (ushort map in options.PopulationMaps.Distinct().DefaultIfEmpty((ushort)0))
        {
            var scope = new EntitySpace(channel, map, GroupId: options.GroupId);
            var directory = new PopulationDirectory(scope, TimeSpan.FromSeconds(15));
            if (!directory.ApplyLayout(1, [assignment])) throw new InvalidOperationException("Bad map assignment.");
            reports.Add(new MapPopulation(host, scope, assignment, directory));
        }
        return new MapRegion(host, key, service, stopping, reports.ToArray(), log);
    }

    private async ValueTask TickAsync(RegionTurn turn)
    {
        await _service.OnTimerAsync();
        foreach (var report in _reports)
            if (report.CloseStep(_service.State) is { } sample)
                _log?.LogDebug("Population {Scope} sequence {Sequence}, active {Active}, coverage {Coverage}.",
                    sample.Scope, sample.Sequence, sample.ActivePlayers, report.Read().Status);
    }

    // Session ids are random v4 UUIDs. The separate version-0 namespace lets World address
    // the same reservation by character number without a lookup in a live map index.
    internal static Guid CharacterResource(uint id) => new(unchecked((int)id), 0, 0, 0, 0, 0, 0, 0, 0, 0, 1);

    internal static bool IsTransfer(BatchItem item) => item.Kind == BatchKind.WorldPacket &&
        PacketHeader.ReadId(item.Packet!) == Msg.MW_STARTTELEPORT_REQ;

    internal ValueTask<Admission> SubmitAsync(BatchItem item, Action? completed = null)
    {
        var kind = item.Kind switch
        {
            BatchKind.ClientDisconnected => RegionInput.Disconnect,
            BatchKind.WorldPacket when IsTransfer(item) => RegionInput.Transfer,
            BatchKind.WorldConnected or BatchKind.WorldPacket or BatchKind.WorldDisconnected => RegionInput.Coordinated,
            BatchKind.ClientPacket when item.Session!.IsControl ||
                PacketHeader.ReadId(item.Packet!) == Msg.CS_CONNECT_REQ => RegionInput.Coordinated,
            BatchKind.ClientPacket when PacketHeader.ReadId(item.Packet!) == Msg.CS_PROTECTEDADD_REQ => RegionInput.Durable,
            BatchKind.ClientPacket => RegionInput.Command,
            _ => throw new ArgumentOutOfRangeException(nameof(item))
        };
        var resource = kind == RegionInput.Transfer
            ? CharacterResource(new PacketReader(item.Packet!).ReadUInt32())
            : item.Session?.SessionId.Value ?? default;
        return Loop.PostAsync(async turn =>
        {
            await item.DispatchAsync(_service, _stopping, turn);
            completed?.Invoke();
        }, item.Packet?.Length ?? 1, resource, kind);
    }

    public void Dispose()
    {
        _timer.Dispose();
        foreach (var report in _reports) report.Dispose();
    }
}

/// <summary>Reserve a disconnect slot for every accepted session until its cleanup has run.
/// Each socket has at most one paused producer. World has its own extra producer slot.</summary>
internal sealed class RegionConnections(MapRegion map, MapService service, int limit)
{
    internal static RegionLimits Limits(int connections) => new()
    {
        MaxRegions = 1, MaxItems = 512, MaxBytes = 4 << 20,
        MaxDisconnects = connections, MaxWriters = connections + 1,
        WriterBytes = (long)(connections + 1) * PacketHeader.MaxPacketSize
    };

    private int _connections;
    private void Release() => Interlocked.Decrement(ref _connections);

    internal async ValueTask ConnectAsync(ClientConnection connection)
    {
        if (Interlocked.Increment(ref _connections) > limit)
        {
            Release();
            throw new InvalidOperationException("Map connection limit reached.");
        }
        try
        {
            if (!connection.IsAuthenticatedControl)
            {
                // Sets only this socket's immutable session identity before its first read.
                await service.OnClientConnectedAsync(connection);
                return;
            }

            // Authenticated control claims a singleton on MapService. Do that on its writer.
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Require(await map.Loop.PostAsync(async _ =>
            {
                await service.OnClientConnectedAsync(connection);
                ready.SetResult();
            }, kind: RegionInput.Coordinated));
            await AwaitDispatch(ready.Task);
        }
        catch
        {
            if (connection.State == null) Release();
            throw;
        }
    }

    internal async ValueTask SendAsync(BatchItem item)
    {
        if (item.Kind == BatchKind.ClientDisconnected)
        {
            if (item.Session == null) return; // refused before admission
            Require(await map.SubmitAsync(item, Release));
        }
        else if (MapRegion.IsTransfer(item) || item.Kind == BatchKind.WorldDisconnected)
        {
            // Preserve World stream order across targeted transfers and reconnects.
            // The previous transport must be retired before its replacement can send.
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Require(await map.SubmitAsync(item, ready.SetResult));
            await AwaitDispatch(ready.Task);
        }
        else Require(await map.SubmitAsync(item));
    }

    private async Task AwaitDispatch(Task ready)
    {
        if (await Task.WhenAny(ready, map.Loop.Faulted) != ready)
            throw new InvalidOperationException("Map stopped during dispatch.", await map.Loop.Faulted);
    }

    private static void Require(Admission result)
    {
        if (result != Admission.Accepted) throw new InvalidOperationException($"Map input refused ({result}).");
    }
}
