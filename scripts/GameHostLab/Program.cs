using System.Net.Sockets;
using System.Runtime.InteropServices;
using FourOpen.Communication;
using FourOpen.Communication.GameHost;
using FourOpen.Orchestrator.Host.Infrastructure;

namespace FourOpen.Game.Lab;

internal static class Program
{
    internal static bool WithConsole => Environment.GetEnvironmentVariable("FOUROPEN_LAB_CONSOLE") == "1";
    internal static bool Manual => Environment.GetEnvironmentVariable("FOUROPEN_LAB_MANUAL") == "1";
    internal static TimeSpan Duration => TimeSpan.FromSeconds(Manual ? 600 : WithConsole ? 150 : 75);
    internal static bool LostReply => Environment.GetEnvironmentVariable("FOUROPEN_LAB_LOST_REPLY") == "1";
    private static async Task Main(string[] args)
    {
        if (args is ["keys", var path]) { LabPeers.Issue(path); return; }
        if (args is ["enrollment", var port]) { await EnrollmentProbe.RunAsync(ushort.Parse(port)); return; }
        using var timeout = new CancellationTokenSource(Duration);
        using var termination = PosixSignalRegistration.Create(PosixSignal.SIGTERM,
            signal => { signal.Cancel = true; timeout.Cancel(); });
        if (Path.Exists("/var/run/docker.sock") || Path.Exists("/run/docker.sock"))
            throw new InvalidOperationException("No Docker socket is permitted in a lab container.");
        switch (args)
        {
            case ["host", "a" or "b"]: await EmptyHost.RunAsync(args[1], timeout.Token); break;
            case ["agent", "a" or "b" or "c"]: await NodeAgent.RunAsync(args[1], timeout.Token); break;
            case ["population"]: await LabPopulation.RunAsync(timeout.Token); break;
            case ["control"]: await ControlAsync(timeout.Token); break;
            default: throw new ArgumentException("Expected a disposable Game Host lab role.");
        }
    }

    private static async Task ControlAsync(CancellationToken token)
    {
        if (Path.Exists("/service") || Path.Exists("/adapter") || Path.Exists("/report") || Path.Exists("/inputs"))
            throw new InvalidOperationException("Unexpected access to the game service or adapter.");
        ServiceGrant Grant(string node) => new($"host-{node}", $"node-{node}", PeerRole.GameHost,
            LabPeers.Digest(node), Capability.Simulation | Capability.Restart);
        List<NodeGrant> nodes = [new("node-a", "agent-a"), new("node-b", "agent-b")];
        List<ServiceGrant> grants = [Grant("a"), Grant("b")];
        if (WithConsole)
        {
            nodes.Add(new("node-c", "agent-c"));
            grants.Add(new("population", "node-c", PeerRole.Population, LabPeers.Digest("c"), Capability.Population));
        }
        var directory = new GameDirectory(LabPeers.Control, LabPeers.Revision, nodes, grants);

        async Task<(AgentSession Session, PeerChannel Channel)> AcceptAsync(string node)
        {
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint($"/links/{node}/control.sock"));
            listener.Listen(1);
            var connection = await listener.AcceptAsync(token);
            var channel = await PeerChannel.AcceptAsync(new NetworkStream(connection, true),
                LabPeers.Credentials(LabPeers.Control, LabPeers.Agent(node)), token);
            try
            {
                var message = await channel.ReadAsync(token);
                if (message is not { Kind: "directory.boot", AssignmentRevision: 7 })
                    throw new InvalidDataException("An agent must open a new session.");
                var boot = GameWire.ReadPayload<LabBoot>(message);
                var session = directory.Open(channel.AuthenticatedPeer, boot.NodeId, boot.BootId);
                await channel.WriteAsync(new GameEnvelope(2, "directory.open", 1, LabPeers.Control, session.Agent,
                    Guid.NewGuid(), message.CorrelationId, DateTimeOffset.UtcNow.AddSeconds(15), 7,
                    GameWire.WritePayload(session)), token);
                if (directory.Apply(session, await channel.ReadAsync(token)) != DirectoryUpdate.Accepted)
                    throw new InvalidDataException("Missing initial inventory.");
                return (session, channel);
            }
            catch { await channel.DisposeAsync(); throw; }
        }

        const string pending = "/state/pending";
        var yaml = LabPeers.Yaml;
        var user = LabPeers.Operator;
        var installed = new InstalledWorld(LabPeers.Scope, 0, Names.Hash(yaml), "runtime-lab-2", "game-database",
            Names.Hash("disposable"), [new("node-a", 2, 2, 16 << 20), new("node-b", 2, 2, 16 << 20)]);
        if (LostReply && File.Exists(pending))
        {
            var link = await AcceptAsync("a");
            await using var channel = link.Channel;
            var reopened = new GameHostRestarts("/state", directory, actor => actor == user ? installed : null,
                agent => agent == link.Session.Agent ? new GameAgentConnection(link.Session, channel) : null,
                TimeProvider.System);
            var recovered = await reopened.VerifyAsync(user, Guid.Parse(await File.ReadAllTextAsync(pending, token)), token);
            if (recovered is not [{ Outcome: HostOutcome.Succeeded }, { Outcome: null }])
                throw new InvalidDataException("The original restart could not be verified.");
            Console.WriteLine("P4 recovered the first receipt. The second host was never issued a restart.");
            return;
        }
        if (WithConsole)
        {
            var management = await LabManagement.PrepareAsync(token);
            await using var app = management.App;
            var clients = await Task.WhenAll(AcceptAsync("a"), AcceptAsync("b"), AcceptAsync("c"));
            await using var first = clients[0].Channel;
            await using var second = clients[1].Channel;
            await using var third = clients[2].Channel;
            var reader = new ConsoleAgent(directory, clients[2].Session, third, token);
            var interactive = clients.Take(2).Select(l => new ConsoleAgent(directory, l.Session, l.Channel, token)).ToArray();
            var routes = new System.Collections.Concurrent.ConcurrentDictionary<PeerIdentity, IGameAgent>(
                interactive.ToDictionary(l => l.Link.Agent, l => (IGameAgent)l));
            var commands = new GameHostRestarts("/state", directory,
                actor => actor == management.Actor ? installed : null,
                agent => routes.GetValueOrDefault(agent), TimeProvider.System);
            var population = new PopulationQueries(directory,
                agent => agent == reader.Link.Agent ? reader : null, TimeProvider.System);
            GameWorldEndpoints.Map(app, commands, yaml, population);
            await app.StartAsync(token);
            PeerChannel? recovery = null;
            try
            {
                await File.WriteAllTextAsync("/state/ready", "HTTPS", token);
                if (LostReply)
                {
                    try
                    {
                        await interactive[0].Completion;
                        throw new InvalidDataException("Agent A unexpectedly replied.");
                    }
                    catch (IOException) { } // The Agent exited before sending its receipt.
                    var newLink = await AcceptAsync("a");
                    recovery = newLink.Channel;
                    routes[newLink.Session.Agent] = new GameAgentConnection(newLink.Session, recovery);
                    await File.WriteAllTextAsync("/state/reconnected", "lookup", token);
                }
                while (!File.Exists("/state/finished"))
                    await Task.Delay(TimeSpan.FromMilliseconds(100), token);
                var views = commands.History(management.Actor);
                if (Manual)
                {
                    // Closing a draft or cancelling a preview is a valid interactive run.
                    // Never accept a plan implicitly just to finish a demonstration.
                    var attempted = views.Where(v => v.Phase != "Preview").ToArray();
                    string[] services = [];
                    if (attempted.Length > 0)
                    {
                        if (attempted is not [{ Phase: "Closed" } completed] ||
                            completed.Steps.Length is < 1 or > 2 ||
                            completed.Steps.Any(s => s.Outcome != HostOutcome.Succeeded))
                            throw new InvalidDataException("Unsuccessful or unresolved manual restart.");
                        services = completed.Steps.Select(s => s.Service).ToArray();
                        foreach (var target in completed.Plan.Targets)
                            await interactive.Single(x => x.Link == target.Route.Link).Completion.WaitAsync(token);
                        await LabManagement.CheckAuditAsync(app, management.Actor, completed.Plan.PlanId, token);
                    }
                    await File.WriteAllLinesAsync("/state/manual-result", services, token);
                    Console.WriteLine("Interactive Game Host session closed.");
                    return;
                }
                if (views is not [{ Phase: "Closed" } confirmed, { Phase: "Preview" }] ||
                    confirmed.Steps is not [{ Outcome: HostOutcome.Succeeded }, var last] ||
                    last.Outcome != (LostReply ? null : HostOutcome.Succeeded))
                    throw new InvalidDataException("Expected one discarded preview and one confirmed group.");
                if (!LostReply)
                    await Task.WhenAll(interactive.Select(x => x.Completion)).WaitAsync(token);
                await LabManagement.CheckAuditAsync(app, management.Actor, confirmed.Plan.PlanId, token);
                Console.WriteLine(LostReply
                    ? "P4 verified the operator, audit and first receipt after Agent reconnection. No second restart."
                    : "P4 verified the operator, audit, two new processes and durable receipts.");
            }
            finally
            {
                if (recovery != null) await recovery.DisposeAsync();
                await third.DisposeAsync();
                await ((Task)reader.Completion).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (Manual || LostReply)
                {
                    // Release any Agents still waiting for a command without sending one.
                    if (Manual) await first.DisposeAsync();
                    await second.DisposeAsync();
                    await ((Task)Task.WhenAll(interactive.Select(c => c.Completion)))
                        .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
                await app.StopAsync(CancellationToken.None);
            }
            return;
        }

        var links = await Task.WhenAll(AcceptAsync("a"), AcceptAsync("b"));
        await using var a = links[0].Channel;
        await using var b = links[1].Channel;
        var agents = links.ToDictionary(l => l.Session.Agent, l => new GameAgentConnection(l.Session, l.Channel));
        var restarts = new GameHostRestarts("/state", directory, actor => actor == user ? installed : null,
            agent => agents.GetValueOrDefault(agent), TimeProvider.System);

        // A disposable approval belongs only to these two empty containers and their current generations.
        var plan = restarts.Preview(user, yaml);
        Console.WriteLine($"Approved lab group of {plan.Targets.Length} hosts via authenticated Agents.");
        var result = await restarts.ConfirmAsync(user, plan.PlanId, plan.Approval, token);
        if (LostReply)
        {
            if (result is not [{ Outcome: HostOutcome.Unknown }, { Outcome: null }])
                throw new InvalidDataException("Management did not stop at an uncertain result.");
            await File.WriteAllTextAsync(pending, plan.PlanId.ToString(), token);
            Console.WriteLine("Restart outcome unknown. Closing the control process without a retry.");
            return;
        }
        foreach (var status in result)
            if (status.Outcome != HostOutcome.Succeeded)
                throw new InvalidOperationException($"Agent step for {status.Service} returned {status.Outcome}.");
        foreach (var link in links)
            if (directory.Apply(link.Session, await link.Channel.ReadAsync(token)) != DirectoryUpdate.Accepted)
                throw new InvalidDataException("Missing refreshed inventory.");
        var current = directory.Discover(Capability.Restart);
        if (current.Length != 2 || !plan.Targets.All(t => current.Any(r => r.Service == t.Route.Service &&
            r.Link == t.Route.Link && r.ProcessId != t.Route.ProcessId && r.Generation > t.Route.Generation &&
            r.ContainerId == t.Route.ContainerId)))
            throw new InvalidDataException("Replacement identities did not advance.");
        if (!(await restarts.VerifyAsync(user, plan.PlanId, token)).SequenceEqual(result))
            throw new InvalidDataException("The durable control journal disagrees with the verified result.");
        Console.WriteLine("P4 verified both new processes and receipts with no Docker or game socket.");
    }
}
