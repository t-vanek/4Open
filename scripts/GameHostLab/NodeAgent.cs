using FourOpen.Agent.Worker;
using FourOpen.Communication;
using FourOpen.Communication.GameHost;

namespace FourOpen.Game.Lab;

internal static class NodeAgent
{
    private const long Revision = LabPeers.Revision;

    internal static async Task RunAsync(string node, CancellationToken token)
    {
        if (node is not ("a" or "b" or "c")) throw new ArgumentOutOfRangeException(nameof(node));
        if (Path.Exists("/var/run/docker.sock") || Path.Exists("/run/docker.sock"))
            throw new InvalidOperationException("The lab Agent must have no Docker socket.");

        var agent = LabPeers.Agent(node);
        bool population = node == "c";
        var host = population ? LabPeers.Population : LabPeers.Host(node);
        var digest = LabPeers.Digest(node);
        var clock = TimeProvider.System;
        const string identity = "/state/machine";
        bool reopening = File.Exists(identity);
        if (!reopening) await File.WriteAllTextAsync(identity, Guid.NewGuid().ToString(), token);
        var journal = new PatchJournal("/state/agent", "lab", Guid.Parse(await File.ReadAllTextAsync(identity, token)),
            clock, createIfMissing: !reopening);
        await using var control = await LabPeers.ConnectAsync("/link/control.sock", agent, LabPeers.Control, token);
        var session = await OpenAsync(control, agent, "node-" + node, token);
        var registration = new GameHostRegistration(session, LabPeers.Control, Revision, clock);

        async Task<ServiceObservation> ProbeAsync(ServiceObservation local, CancellationToken ct)
        {
            if (local is not { Managed: true, Running: true, Hello: null } ||
                local.ServiceId != host.Id || local.Digest != digest)
                throw new InvalidDataException("Local inventory does not match the assigned host.");

            await using var service = await LabPeers.ConnectAsync("/service/host.sock", agent, host, ct);
            await service.WriteAsync(new GameEnvelope(GameWire.Version, "service.probe", 1, agent, host,
                Guid.NewGuid(), session.SessionId, clock.GetUtcNow().AddSeconds(15), Revision,
                GameWire.WritePayload(new { }), Generation: local.Generation), ct);
            var hello = await service.ReadAsync(ct);
            var entry = registration.Register(service.AuthenticatedPeer, hello, local);
            if (entry.Hello?.Offered != (population ? Capability.Population : Capability.Simulation | Capability.Restart))
                throw new InvalidDataException("Unexpected service capabilities.");
            return entry;
        }

        long sequence = 0;
        async Task<(ServiceObservation? Entry, DateTimeOffset Deadline, long Timestamp, TimeSpan Lifetime)> RenewAsync()
        {
            ServiceObservation? entry;
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (population) probe.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                entry = await ProbeAsync(await LocalController.ObserveAsync(probe.Token), probe.Token);
            }
            catch (Exception ex) when (population && !token.IsCancellationRequested && ex is
                InvalidDataException or IOException or OperationCanceledException or System.Net.Sockets.SocketException
                or System.Security.Authentication.AuthenticationException)
            {
                // A failed measurement withdraws this read-only route, not the Agent.
                entry = null;
            }
            var snapshot = registration.Report(++sequence, true, entry == null ? [] : [entry], []);
            var timestamp = clock.GetTimestamp();
            var lifetime = snapshot.Deadline - clock.GetUtcNow();
            await control.WriteAsync(snapshot, token);
            return (entry, snapshot.Deadline, timestamp, lifetime);
        }

        var latest = await RenewAsync();
        if (latest.Entry != null)
            Console.WriteLine($"{agent.Id} verified {host.Id} generation {latest.Entry.Generation} without a Docker socket.");

        async Task<GameEnvelope> WaitForCommandAsync()
        {
            if (!Program.WithConsole || reopening && !population)
                return await control.ReadAsync(token);

            // A cancelled read closes the TLS channel. Keep exactly one receive alive
            // while the operator reviews the plan, and renew inventory independently.
            using var receive = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), clock);
            var command = control.ReadAsync(receive.Token);
            try
            {
                while (!command.IsCompleted)
                {
                    var tick = timer.WaitForNextTickAsync().AsTask();
                    if (await Task.WhenAny(command, tick) == command || !await tick || command.IsCompleted)
                        break;
                    latest = await RenewAsync();
                }
            }
            catch
            {
                // Drain the pending read without replacing the original renewal error.
                await receive.CancelAsync();
                await ((Task)command).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }
            return await command;
        }

        if (population)
        {
            try
            {
                while (true)
                {
                    var query = await WaitForCommandAsync();
                    // Continuous queries must not prevent a new authenticated hello.
                    if (clock.GetElapsedTime(latest.Timestamp) >= TimeSpan.FromSeconds(2))
                        latest = await RenewAsync();
                    if (latest.Entry is not { } entry || query.Deadline <= clock.GetUtcNow()) continue;
                    var local = new ServiceRoute(session, Revision, host, entry.ContainerId, digest, entry.Generation,
                        entry.ProcessId, Capability.Population);
                    var reader = new PopulationControl(LabPeers.Control, local, LocalController.ObserveAsync,
                        ct => LabPeers.ConnectAsync("/service/host.sock", agent, host, ct), clock);
                    try
                    {
                        var answer = await reader.ReadAsync(control.AuthenticatedPeer, query, token);
                        if (answer.Deadline > clock.GetUtcNow()) await control.WriteAsync(answer, token);
                    }
                    catch (InvalidDataException)
                    {
                        // A stale query for the preceding process has no valid answer.
                    }
                }
            }
            catch (EndOfStreamException)
            {
                Console.WriteLine("Population Agent disconnected from management.");
                return;
            }
        }

        var initial = latest.Entry! with { Hello = null };
        GameEnvelope request;
        try { request = await WaitForCommandAsync(); }
        catch (EndOfStreamException) when (Program.Manual || Program.LostReply && node == "b")
        {
            Console.WriteLine($"{agent.Id} closed without receiving a restart.");
            return;
        }
        if (request.Kind != (reopening ? "host.lookup" : "host.restart") || request.AssignmentRevision != Revision)
            throw new InvalidDataException("Unexpected lab action for this session.");

        // Build the route from the local adapter and the authenticated service. The
        // controller independently rechecks Docker before applying the restart.
        var current = await LocalController.ObserveAsync(token);
        ServiceRoute? Observe(string serviceId)
        {
            if (serviceId != host.Id || current != initial || latest.Entry == null || current != (latest.Entry with { Hello = null }) ||
                clock.GetUtcNow() >= latest.Deadline || clock.GetElapsedTime(latest.Timestamp) >= latest.Lifetime)
                return null;
            var hello = latest.Entry.Hello!;
            return new(session, Revision, hello.Identity, current.ContainerId, current.Digest,
                current.Generation, current.ProcessId, hello.Offered);
        }

        bool Allowed(HostRestart command) => command.OperatorId == LabPeers.Operator &&
            command.Target.Link.Agent == session.Agent && command.Target.Link.NodeId == session.NodeId &&
            (reopening || command.Target.Link == session) && command.Target.AssignmentRevision == Revision &&
            command.Target.Service == host && command.Target.Digest == digest;
        var handler = new GameHostControl(journal, LabPeers.Control, session, Allowed, Observe,
            (command, ct) => LocalController.RestartAsync(command, request.Deadline, ct), clock);
        var response = await handler.HandleAsync(control.AuthenticatedPeer, request, token);
        var result = GameWire.ReadPayload<HostResult>(response);
        if (result.Outcome != HostOutcome.Succeeded || !result.Recorded)
        {
            await control.WriteAsync(response, token);
            throw new InvalidOperationException($"Restart of {host.Id} returned {result.Outcome}.");
        }

        if (reopening)
        {
            await control.WriteAsync(response, token);
            Console.WriteLine("agent-a resolved host.lookup from its reopened journal.");
            return;
        }
        var next = await LocalController.ObserveAsync(token);
        if (next.ContainerId != initial.ContainerId || next.Generation <= initial.Generation ||
            next.ProcessId == initial.ProcessId)
            throw new InvalidDataException("The original container must have a new process and a higher generation.");
        var replacement = await ProbeAsync(next, token);
        var final = registration.Report(++sequence, true, [replacement], []);
        if (Program.LostReply && node == "a")
        {
            Console.WriteLine("agent-a exiting after a durable restart, before host.result.");
            Environment.Exit(42);
        }
        await control.WriteAsync(response, token);
        await control.WriteAsync(final, token);
        Console.WriteLine($"{agent.Id} confirmed {host.Id} generation {next.Generation} with a new process.");
    }

    private static async Task<AgentSession> OpenAsync(PeerChannel control, PeerIdentity agent, string nodeId,
        CancellationToken token)
    {
        var bootId = Guid.NewGuid();
        var boot = new GameEnvelope(GameWire.Version, "directory.boot", 1, agent, LabPeers.Control,
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(15), Revision,
            GameWire.WritePayload(new LabBoot(nodeId, bootId)));
        await control.WriteAsync(boot, token);
        var opened = await control.ReadAsync(token);
        if (opened.Kind != "directory.open" || opened.CorrelationId != boot.CorrelationId ||
            opened.AssignmentRevision != Revision || boot.Deadline <= DateTimeOffset.UtcNow)
            throw new InvalidDataException("Unexpected directory response.");
        var session = GameWire.ReadPayload<AgentSession>(opened);
        if (session.Agent != agent || session.NodeId != nodeId || session.BootId != bootId || session.SessionId == Guid.Empty)
            throw new InvalidDataException("Directory opened a different Agent session.");
        return session;
    }
}
