using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using FourOpen.Communication.GameHost;
using FourOpen.Game.Configuration;
using FourOpen.Game.Host;
using FourOpen.Game.Population;

namespace FourOpen.Game.Lab;

/// <summary>One read-only projection of the two channels. Identity and ownership
/// come from the lab layout, never from the first report received on a socket.</summary>
internal static class LabPopulation
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var world = GameWorldManifest.Read(LabPeers.Yaml);
        if (world.Spec.Services is not [{ Name: "population", Replicas: 1 } service] ||
            world.Spec.Channels is not [_, _] || world.Spec.Simulation.Modules[0].Settings.SampleIntervalSeconds != 5)
            throw new InvalidDataException("Expected the two-channel Population lab.");
        var local = LabPeers.Population;
        var anchor = DateTimeOffset.UtcNow;
        var uptime = Stopwatch.StartNew();
        DateTimeOffset MeasurementTime() => anchor + uptime.Elapsed;
        var agent = LabPeers.Agent("c");
        var process = Guid.NewGuid();
        var maps = new Dictionary<EntitySpace, PopulationDirectory>();
        var handlers = new List<Task>();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        foreach (var (node, channel) in new[] { ("a", world.Spec.Channels[0]), ("b", world.Spec.Channels[1]) })
        {
            var host = LabPeers.Host(node);
            var expected = new RegionAssignment("empty-" + node, host.Id, 1);
            var space = new EntitySpace(channel, 0, World: local.Scope.World, Environment: local.Scope.Environment);
            var map = new PopulationDirectory(space, TimeSpan.FromSeconds(service.Settings.MaxSampleAgeSeconds));
            if (!map.ApplyLayout(1, [expected])) throw new InvalidDataException("Invalid lab layout.");
            maps.Add(space, map);
            var receiver = new PopulationReceiver(map);
            handlers.Add(ServeAsync($"/inputs/{node}/input.sock", host, (sender, frame) =>
            {
                if (!receiver.TryAccept(frame, sender, local, LabPeers.Revision, expected, MeasurementTime()))
                    return null;
                int players = frame.Payload.GetProperty(nameof(RegionPopulationSample.ActivePlayers)).GetInt32();
                Console.WriteLine($"Accepted {sender.Id} sequence {frame.Sequence} step {frame.Step} players {players}.");
                return frame with { Source = local, Target = sender, Kind = "population.accepted",
                    MessageId = Guid.NewGuid(), Payload = GameWire.WritePayload(new { }) };
            }, lifetime.Token));
        }
        var channels = world.Spec.Channels.ToDictionary(c => c, c => new PopulationChannel(local.Scope, c, maps));
        long sequence = 0;
        long generation = 0;
        Guid session = default;

        GameEnvelope? Respond(PeerIdentity sender, GameEnvelope frame)
        {
            if (frame.AssignmentRevision != LabPeers.Revision || frame.Generation is not > 0) return null;
            if (frame.Kind == "service.probe" && !frame.Payload.EnumerateObject().Any())
            {
                if (generation != 0 && generation != frame.Generation) return null;
                generation = frame.Generation.Value;
                session = frame.CorrelationId;
                var hello = new ServiceHello(local, process, generation, Capability.Population);
                return new(GameWire.Version, "service.hello", 1, local, sender, Guid.NewGuid(), session,
                    DateTimeOffset.UtcNow.AddSeconds(10), LabPeers.Revision, GameWire.WritePayload(hello),
                    Sequence: ++sequence, Generation: generation);
            }
            if (frame.Kind != "population.query" || session == Guid.Empty || frame.Generation != generation)
                return null;
            var target = GameWire.ReadPayload<PopulationQuery>(frame).Target;
            if (target.Link.Agent != agent || target.Link.NodeId != "node-c" || target.Link.SessionId != session ||
                target.Service != local || target.ProcessId != process || target.Digest != LabPeers.Digest("c"))
                return null;
            var query = PopulationQuery.Read(frame, target);
            if (!channels.TryGetValue(query.Channel, out var projection)) return null;
            var view = projection.Read(MeasurementTime());
            long? age = view.OldestAge == null ? null : (long)Math.Ceiling(view.OldestAge.Value.TotalMilliseconds);
            return query.Respond(frame, new(local.Scope.Environment, local.Scope.World, query.Channel,
                view.Status.ToString(), view.KnownPlayers, view.CoveredRegions, view.ExpectedRegions, age));
        }

        handlers.Add(ServeAsync("/service/host.sock", agent, Respond, lifetime.Token));
        try
        {
            if (!handlers.Any(t => t.IsCompleted))
            {
                await File.WriteAllBytesAsync("/service/ready.tmp",
                    JsonSerializer.SerializeToUtf8Bytes(new { ProcessId = process, Step = 0 }), token);
                File.Move("/service/ready.tmp", "/service/ready.json", overwrite: true);
            }
            await Task.WhenAny(handlers);
        }
        finally
        {
            await lifetime.CancelAsync();
            await Task.WhenAll(handlers);
        }
    }

    private static async Task ServeAsync(string path, PeerIdentity peer,
        Func<PeerIdentity, GameEnvelope, GameEnvelope?> handle, CancellationToken token)
    {
        var credentials = LabPeers.Credentials(LabPeers.Population, peer);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        File.Delete(path);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(4);
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var socket = await listener.AcceptAsync(token);
                await using var channel = await PeerChannel.AcceptAsync(new NetworkStream(socket), credentials, token);
                var frame = await channel.ReadAsync(token);
                if (frame.Kind == "population.query" && File.Exists("/service/slow-read"))
                {
                    // Fault injection by the isolated runner only. Neither the Agent
                    // nor management has write access to this private directory.
                    File.Delete("/service/slow-read");
                    await Task.Delay(TimeSpan.FromSeconds(4), token);
                }
                var answer = handle(channel.AuthenticatedPeer, frame);
                if (answer != null) await channel.WriteAsync(answer, token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException
                or OperationCanceledException or InvalidDataException)
            {
                if (!token.IsCancellationRequested) Console.Error.WriteLine($"Input discarded: {ex.GetType().Name}");
            }
        }
    }
}
