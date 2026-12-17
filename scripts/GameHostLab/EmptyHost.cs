using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using FourOpen.Communication.GameHost;
using FourOpen.Game.Runtime;
using FourOpen.Game.Host;

namespace FourOpen.Game.Lab;

internal static class EmptyHost
{
    private const string SocketPath = "/service/host.sock";
    private const string ReadyPath = "/service/ready.json";

    internal static async Task RunAsync(string node, CancellationToken token)
    {
        if (node is not ("a" or "b")) throw new ArgumentOutOfRangeException(nameof(node));
        if (token.IsCancellationRequested) return;
        var host = LabPeers.Host(node);
        var processId = Guid.NewGuid();
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        // Each lab node has its own disposable /service volume. A killed process may
        // leave its socket behind. Never accept a path from the command line or wire.
        File.Delete(SocketPath);
        listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
        listener.Listen(4);

        var profile = GameHostProfile.Read(LabPeers.Yaml, "node-" + node);
        if (profile.Scope != host.Scope || profile.Channels.Count != 2)
            throw new InvalidDataException("Expected the two-channel lab world.");
        var channel = profile.Channels[node == "a" ? 0 : 1];
        var space = new EntitySpace(channel, 0, World: host.Scope.World, Environment: host.Scope.Environment);
        var key = new RegionKey(space, $"empty-{node}");
        await using var reports = Directory.Exists("/report") ? HostReports.Open(host, key) : null;
        await using var runtime = new RegionRuntime(profile.Limits);
        var region = runtime.AddRegion(key);
        // A process in the optional journey is ready only after it has verified
        // its own projection. Management and the other host cannot open this DB.
        var journey = node == "a" && Directory.Exists("/journey")
            ? await GameJourney.OpenAsync(region, token) : null;
        string temporary = $"{ReadyPath}.{processId:N}.tmp";
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var tick = region.Schedule(TimeSpan.Zero, async turn =>
        {
            // Complete each started publication, including during an orderly shutdown.
            var data = JsonSerializer.SerializeToUtf8Bytes(new { ProcessId = processId, turn.Step });
            await File.WriteAllBytesAsync(temporary, data);
            File.Move(temporary, ReadyPath, overwrite: true);
            reports?.CloseStep(journey?.ActivePlayers ?? 0);
            started.TrySetResult();
        }, profile.TargetStep);

        // Never announce a new process while the preceding process's health file is visible.
        if (await Task.WhenAny(started.Task, region.Faulted) == region.Faulted) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var probes = AnswerProbesAsync(listener, node, processId, lifetime.Token);
        if (await Task.WhenAny(probes, region.Faulted) == region.Faulted)
            await lifetime.CancelAsync(); // runtime disposal surfaces the failed tick
        await probes;
    }

    private static async Task AnswerProbesAsync(Socket listener, string node, Guid processId, CancellationToken token)
    {
        var host = LabPeers.Host(node);
        var agent = LabPeers.Agent(node);
        var credentials = LabPeers.Credentials(host, agent);
        long sequence = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var socket = await listener.AcceptAsync(token);
                await using var stream = new NetworkStream(socket, ownsSocket: false);
                await using var channel = await PeerChannel.AcceptAsync(stream, credentials, token);
                var probe = await channel.ReadAsync(token);
                if (probe is not { Kind: "service.probe", Generation: > 0, AssignmentRevision: > 0,
                        Sequence: null, Step: null, OperationId: null } || probe.Payload.EnumerateObject().Any())
                    continue;

                var generation = probe.Generation.Value;
                var hello = new ServiceHello(host, processId, generation, Capability.Simulation | Capability.Restart);
                await channel.WriteAsync(new GameEnvelope(GameWire.Version, "service.hello", 1,
                    host, agent, Guid.NewGuid(), probe.CorrelationId, DateTimeOffset.UtcNow.AddSeconds(10),
                    probe.AssignmentRevision, GameWire.WritePayload(hello),
                    Sequence: checked(++sequence), Generation: generation), token);
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or InvalidDataException
                or OperationCanceledException or SocketException { SocketErrorCode: SocketError.ConnectionAborted
                    or SocketError.ConnectionReset or SocketError.NotConnected or SocketError.Shutdown })
            {
                // A failed probe ends only this connection. The region keeps ticking.
                if (!token.IsCancellationRequested) Console.Error.WriteLine($"Probe rejected: {ex.GetType().Name}");
            }
        }
    }
}
