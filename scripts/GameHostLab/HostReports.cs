using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Channels;
using FourOpen.Communication.GameHost;
using FourOpen.Game.Host;
using FourOpen.Game.Population;
using FourOpen.Game.Recovery;
using FourOpen.Game.Runtime;

namespace FourOpen.Game.Lab;

/// <summary>One empty region with a stable assignment across a process restart.
/// No network wait on the region writer. A newer absolute sample may replace an unsent one.</summary>
internal sealed class HostReports : IAsyncDisposable
{
    private const string State = "/state/reporter.json";
    private readonly RegionKey _region;
    private readonly PeerIdentity _host;
    private readonly PopulationTimeline _timeline;
    private readonly long _elapsed;
    private readonly Stopwatch _uptime = Stopwatch.StartNew();
    private sealed record Publication(GameEnvelope Envelope, byte[] Snapshot);
    private readonly Channel<Publication> _latest = Channel.CreateBounded<Publication>(
        new BoundedChannelOptions(1) { SingleWriter = true, SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _sender;
    private volatile bool _failed;

    internal static HostReports? Open(PeerIdentity host, RegionKey region)
    {
        PopulationTimeline timeline;
        try
        {
            timeline = PopulationTimeline.RestoreSnapshot(LabPeers.WorldId, 1, region, File.ReadAllBytes(State));
        }
        catch (FileNotFoundException)
        {
            timeline = new PopulationTimeline(LabPeers.WorldId, 1, region);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // Do not overwrite an invalid snapshot with a made-up new sequence.
            Console.Error.WriteLine("Population reporting suspended. Checkpoint cannot be restored.");
            return null;
        }
        return new(host, region, timeline);
    }

    private HostReports(PeerIdentity host, RegionKey region, PopulationTimeline timeline)
    {
        (_host, _region) = (host, region);
        _timeline = timeline;
        _elapsed = _timeline.ElapsedMs;
        _sender = SendAsync(_stop.Token);
    }

    internal void CloseStep(int activePlayers)
    {
        if (_failed) return;
        var count = _timeline.CloseStep(_timeline.Step + 1, _elapsed + _uptime.ElapsedMilliseconds, activePlayers);
        if (count is not { } command) return;
        var now = DateTimeOffset.UtcNow;
        var assignment = new RegionAssignment(_region.Name, _host.Id, _region.Generation);
        var sample = new RegionPopulationSample(_region.Scope, 1, assignment, command.Sequence, now, command.ActivePlayers);
        var frame = PopulationReceiver.Create(sample, _timeline.Step, _host, LabPeers.Population,
            LabPeers.Revision, now.AddSeconds(5));
        _latest.Writer.TryWrite(new Publication(frame, _timeline.Snapshot()));
    }

    private async Task PersistAsync(byte[] snapshot)
    {
        try
        {
            await File.WriteAllBytesAsync(State + ".tmp", snapshot);
            File.Move(State + ".tmp", State, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _failed = true;
            Console.Error.WriteLine("Population reporting suspended. Checkpoint unavailable.");
        }
    }

    private async Task SendAsync(CancellationToken token)
    {
        try
        {
            await foreach (var (sample, snapshot) in _latest.Reader.ReadAllAsync(token))
            {
                // The only sender persists the sequence before publication. Slow disk
                // or an absent service can discard a measurement but cannot stall a tick.
                await PersistAsync(snapshot);
                if (_failed) return;
                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(TimeSpan.FromSeconds(2));
                    await using var connection = await LabPeers.ConnectAsync("/report/input.sock", _host,
                        LabPeers.Population, limit.Token);
                    await connection.WriteAsync(sample, limit.Token);
                    // Closing a short-lived TLS connection immediately after writing can
                    // discard an unread sample. Wait only here, never on the region writer.
                    var ack = await connection.ReadAsync(limit.Token);
                    if (ack.Kind != "population.accepted" || ack.CorrelationId != sample.CorrelationId ||
                        ack.AssignmentRevision != sample.AssignmentRevision || ack.Generation != sample.Generation ||
                        ack.Sequence != sample.Sequence || ack.Step != sample.Step || ack.Deadline != sample.Deadline ||
                        ack.MessageId == sample.MessageId || ack.Payload.EnumerateObject().Any())
                        throw new InvalidDataException("Unexpected Population acknowledgement.");
                }
                catch (Exception ex) when (ex is IOException or AuthenticationException or SocketException
                    or OperationCanceledException or InvalidDataException)
                {
                    if (!token.IsCancellationRequested)
                        Console.Error.WriteLine($"Population sample discarded: {ex.GetType().Name}");
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _latest.Writer.TryComplete();
        await _stop.CancelAsync();
        await _sender;
        // EmptyHost stops the runtime before this final checkpoint.
        if (!_failed) await PersistAsync(_timeline.Snapshot());
        _stop.Dispose();
        _timeline.Dispose();
    }
}
