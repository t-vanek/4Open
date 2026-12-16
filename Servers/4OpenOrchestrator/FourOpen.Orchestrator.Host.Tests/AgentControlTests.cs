using System.Net;
using FourOpen.Admin.Client;
using FourOpen.Agent.Contracts;
using FourOpen.Agent.Worker;
using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed partial class AgentTests
{
    // Only Docker is simulated. Both authenticated client and agent connections use real sockets.
    private sealed class ActionDocker : HttpMessageHandler
    {
        private readonly Lock _gate = new();
        private int _version;
        private bool _running;
        internal readonly List<string> Calls = [];
        internal volatile bool LoseResult;
        internal bool WorldStopped;
        internal void CrashMap()
        {
            lock (_gate) { _running = false; _version++; }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            lock (_gate)
            {
                var uri = request.RequestUri!;
                if (request.Method == HttpMethod.Get)
                {
                    var name = uri.Segments[^2].TrimEnd('/').Substring("4open-".Length);
                    if (name == "worldsvr")
                        return Task.FromResult(DockerControlTests.Container(WorldStopped ? "exited" : "running",
                            containerId: new string('b', 64)));
                    return Task.FromResult(name == "mapsvr-1-2"
                        ? DockerControlTests.Container(_running ? "running" : "exited", service: name, name: name,
                            started: _version.ToString())
                        : DockerControlTests.Container("running", service: name, name: name));
                }
                Assert.Equal(HttpMethod.Post, request.Method);
                if (uri.Segments[^2].TrimEnd('/') == new string('b', 64))
                {
                    Assert.True(WorldStopped);
                    Assert.Equal("start", uri.Segments[^1]);
                    Calls.Add("world-start");
                    WorldStopped = false;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
                }
                Assert.Equal(new string('a', 64), uri.Segments[^2].TrimEnd('/'));
                var action = uri.Segments[^1] + uri.Query;
                Assert.Contains(action, new[] { "start", "restart?t=-1", "stop?t=-1" });
                _running = action != "stop?t=-1";
                _version++;
                Calls.Add(action);
                return Task.FromResult(new HttpResponseMessage(LoseResult ? HttpStatusCode.BadGateway : HttpStatusCode.NoContent));
            }
        }
    }

    private static async Task CheckRemoteControl(AdminSessionV2 a, AdminSessionV2 b, ActionDocker engine,
        IConfiguration config, ControlDb db, Guid op, CancellationToken ct)
    {
        Assert.False(a.SupportsServicePlans);
        Assert.DoesNotContain("agents.automation", b.Permissions);
        Assert.All(b.State.Services, service => Assert.Null(service.Automation));
        Assert.True(b.SupportsServicePlans);
        Assert.DoesNotContain("services.autostart.write", b.Permissions);
        var map = AgentProtocol.Address(1, 4, 2);
        var target = b.SelectedAgent!.Target;
        Service Item() => b.State.Services.Single(s => s.Id == map);
        Task<ServiceActionPlan> Preview(string action) => b.PreviewServiceActionAsync(new(Guid.NewGuid(), map, action), ct);
        while (b.ReadMonitoring().Source != MonitoringSource.Live) await Task.Delay(100, ct);
        Assert.Equal(ServiceDriver.Agent, Item().Binding!.Driver);
        Assert.Equal("UpgradeRequired", (await Assert.ThrowsAsync<ControlException>(() =>
            a.PreviewServiceActionAsync(new(Guid.NewGuid(), map, "Start"), ct))).Code);
        Assert.Equal("TargetChanged", (await Assert.ThrowsAsync<ControlException>(() =>
            b.PreviewServiceActionAsync(new(Guid.NewGuid(), map, "Start") { Agent = a.SelectedAgent!.Target }, ct))).Code);
        foreach (var global in new[] { target.ServiceId, AgentProtocol.Address(0, 2, 1), AgentProtocol.Address(0, 7, 1) })
        {
            var review = await b.PreviewServiceActionAsync(new(Guid.NewGuid(), global, "Restart"), ct);
            Assert.Equal(global, Assert.Single(review.Targets).ServiceId);
            Assert.Equal(target, review.Agent);
        }
        var world = await b.PreviewServiceActionAsync(new(Guid.NewGuid(), AgentProtocol.Address(1, 3, 1), "Restart"), ct);
        Assert.Equal(3, world.Targets.Length);
        Assert.Empty(engine.Calls);
        var forbidden = await Preview("Start");
        config[$"ServiceGroups:Operators:{op:D}"] = "0";
        Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() =>
            b.ExecuteServiceActionAsync(new(Guid.NewGuid(), Guid.NewGuid(), forbidden.PlanId), ct))).Code);
        config[$"ServiceGroups:Operators:{op:D}"] = null;
        while (b.ReadMonitoring().Source != MonitoringSource.Live || !b.State.Services.Any(s => s.Id == map)) await Task.Delay(100, ct);
        Assert.Empty(engine.Calls);
        var n = 0;
        foreach (var action in new[] { "Start", "Restart", "Stop" })
        {
            var plan = await Preview(action);
            Assert.Equal(target, plan.Agent);
            Assert.Equal(Item().Binding!.ProcessIdentity, Assert.Single(plan.Targets).ProcessIdentity);
            var id = Guid.NewGuid();
            var confirm = new ConfirmServiceAction(Guid.NewGuid(), id, plan.PlanId);
            var accepted = await b.ExecuteServiceActionAsync(confirm, ct);
            Assert.Equal("Accepted", accepted.State);
            Assert.Equal(id, (await b.ExecuteServiceActionAsync(confirm with { RequestId = Guid.NewGuid() }, ct)).OperationId);
            await Assert.ThrowsAsync<ControlException>(() =>
                b.ExecuteServiceActionAsync(new(Guid.NewGuid(), Guid.NewGuid(), plan.PlanId), ct));
            ServiceActionReport report;
            do
            {
                await Task.Delay(150, ct);
                report = await b.GetServiceActionReportAsync(id, ct);
            } while (report.Result.State == "Accepted");
            Assert.True(report.Result.State == "Applied", $"{action} {report.Result.State} {report.Result.ReasonCode}");
            Assert.Equal(Assert.Single(report.Plan.PlannedSteps).StepId, Assert.Single(report.Steps).StepId);
            Assert.Equal(++n, engine.Calls.Count);
            if (action == "Restart")
            {
                // Model a host crash between receiving the agent reply and committing the final state.
                var persisted = await db.AgentOperations.SingleAsync(x => x.OperationId == id, ct);
                persisted.State = "Accepted";
                persisted.ActiveNode = target.NodeId;
                persisted.FinishedMs = null;
                await db.SaveChangesAsync(ct);
                db.Entry(persisted).State = EntityState.Detached;
                while ((await b.GetOperationAsync(id, ct)).State == "Accepted") await Task.Delay(150, ct);
                Assert.Equal("Applied", (await b.GetOperationAsync(id, ct)).State);
                Assert.Equal(n, engine.Calls.Count);
            }
            Assert.Equal("Forbidden", (await Assert.ThrowsAsync<ControlException>(() => a.GetOperationAsync(id, ct))).Code);
            while (Item().Binding?.ProcessIdentity == null || Item().Binding!.ProcessIdentity == plan.Targets[0].ProcessIdentity)
                await Task.Delay(100, ct);
            Assert.Equal(action == "Stop" ? 1u : 4u, Item().StatusCode);
            do
            {
                await Task.Delay(150, ct);
                report = await b.GetServiceActionReportAsync(id, ct);
            } while (report.Verification?.Readiness == ServiceReadiness.Pending);
            Assert.Equal(action == "Stop" ? ServiceReadiness.Stopped : ServiceReadiness.ProcessOnly, report.Verification?.Readiness);
            Assert.Equal(Item().Binding!.ProcessIdentity, report.ResultProcessIdentity);
            Assert.False(report.InstanceReserved);
            Assert.NotNull(report.CompletedUtc);
            Assert.Equal(id, report.Verification!.OperationId);
            Assert.Equal(n, engine.Calls.Count);
        }
        Assert.Equal(new[] { "start", "restart?t=-1", "stop?t=-1" }, engine.Calls);
        Assert.Equal(3, await db.AgentOperations.CountAsync(x => x.OperatorId == op && x.NodeId == target.NodeId &&
            x.ActiveNode == null && x.State == "Applied", ct));
        Assert.Equal(3, await db.Audit.CountAsync(x => x.OperatorId == op && x.Action.StartsWith("Agent.Dispatch/"), ct));
        Assert.True(b.SupportsServiceHistory);
        var query = new ServiceHistoryQuery(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-3),
            DateTimeOffset.UtcNow.AddMinutes(1), map, Limit: 2);
        var first = await b.ListMyServiceActionsAsync(query, ct);
        Assert.Equal(new[] { "Stop", "Restart" }, first.Items.Select(i => i.Action));
        Assert.Equal(ServiceReadiness.Stopped, first.Items[0].Readiness);
        Assert.Equal(ServiceReadiness.ProcessOnly, first.Items[1].Readiness);
        var previous = await b.GetServiceActionReportAsync(first.Items[1].OperationId, ct);
        Assert.Equal(ServiceReadiness.ProcessOnly, previous.Verification!.Readiness);
        Assert.NotNull(first.Continuation);
        var more = query with { RequestId = Guid.NewGuid(), Continuation = first.Continuation };
        Assert.Equal("Start", Assert.Single((await b.ListMyServiceActionsAsync(more, ct)).Items).Action);
        Assert.Equal("InvalidCursor", (await Assert.ThrowsAsync<ControlException>(() =>
            b.ListMyServiceActionsAsync(more with { RequestId = Guid.NewGuid(), Action = "Start" }, ct))).Code);
        Assert.Empty((await b.ListMyServiceActionsAsync(query with { RequestId = Guid.NewGuid(), ServiceId = 1281 }, ct)).Items);

        var attention = query with { RequestId = Guid.NewGuid(), States = ["Unknown", "Failed", "Partial"],
            IncludeReadinessIssues = true };
        Assert.Empty((await b.ListMyServiceActionsAsync(attention, ct)).Items);
        var checkedRow = await db.AgentVerifications.SingleAsync(x => x.OperationId == previous.Result.OperationId, ct);
        checkedRow.Readiness = ServiceReadiness.Degraded;
        await db.SaveChangesAsync(ct);
        var issue = Assert.Single((await b.ListMyServiceActionsAsync(attention with { RequestId = Guid.NewGuid() }, ct)).Items);
        Assert.Equal(previous.Result.OperationId, issue.OperationId);
        Assert.Equal("Applied", issue.State);
        Assert.Equal(ServiceReadiness.Degraded, issue.Readiness);
        checkedRow.Readiness = ServiceReadiness.ProcessOnly;
        await db.SaveChangesAsync(ct);

        engine.LoseResult = true;
        var last = await Preview("Start");
        var unknown = Guid.NewGuid();
        await b.ExecuteServiceActionAsync(new(Guid.NewGuid(), unknown, last.PlanId), ct);
        while ((await b.GetOperationAsync(unknown, ct)).State == "Accepted") await Task.Delay(150, ct);
        Assert.Equal("Unknown", (await b.GetOperationAsync(unknown, ct)).State);
        // The snapshot and the live agent report arrive independently. A process state alone
        // does not yet allow the client to request a preview and see the server reservation.
        while (true)
        {
            var frame = b.ReadMonitoring();
            if (frame.Services.TryGetValue(map, out var service) && service.StatusCode == 4 &&
                service.Binding?.Supports("Restart") == true && frame.AgentFor(service) is { Link: AgentLink.Live } live &&
                live.ControllableIdentity == service.Binding.ProcessIdentity && live.RegisteredId == service.Binding.RegisteredId)
                break;
            await Task.Delay(100, ct);
        }
        Assert.Equal("ReviewRequired", (await Assert.ThrowsAsync<ControlException>(() => Preview("Restart"))).Code);
        var later = DateTimeOffset.UtcNow.AddMinutes(2);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AgentControls.ReleaseChecked(db, target.NodeId, op, unknown, DateTimeOffset.UtcNow));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AgentControls.ReleaseChecked(db, Guid.NewGuid(), op, unknown, later));
        await AgentControls.ReleaseChecked(db, target.NodeId, op, unknown, later);
        Assert.Equal("ManuallyReviewed", (await b.GetOperationAsync(unknown, ct)).ReasonCode);
        await Preview("Restart");
        Assert.Equal(4, engine.Calls.Count);
    }

    [Fact]
    public void RemoteControlNeedsAnExplicitRoleGrantAndRestartNeedsBothPermissions()
    {
        var config = new ConfigurationManager();
        var policy = new AccessPolicy(config);
        var actor = new Operator(Guid.NewGuid(), 1, Guid.NewGuid());
        Assert.False(policy.Can(actor, AccessPolicy.AgentControl));
        config["Permissions:1"] = "agents.control,services.stop";
        Assert.False(policy.Can(actor, AccessPolicy.AgentControl));
        config["Permissions:1"] = "services.read,agents.control,services.stop";
        Assert.True(policy.Can(actor, AccessPolicy.AgentControl));
        Assert.False(policy.CanService(actor, "Restart"));
        config["Permissions:1"] = "services.read,agents.control,services.start,services.stop";
        Assert.True(policy.CanService(actor, "Restart"));
        config["Permissions:3"] = config["Permissions:1"];
        Assert.False(policy.Can(new Operator(actor.Id, 3, actor.Stamp), AccessPolicy.AgentControl));
    }

    [Fact]
    public async Task ProcessJournalBindsRequestAndSurvivesAReplyLossAndRestart()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var node = Guid.NewGuid();
            var journal = new PatchJournal(dir.FullName, "lab", node, TimeProvider.System);
            var service = Guid.NewGuid();
            var session = new AgentSession(Guid.NewGuid(), Guid.NewGuid(), 2, 2000, 10000)
            {
                Registration = new(node, "lab", 3, service), Assignments = [new(service, AgentProtocol.Patch)],
                AllowProcessControl = true
            };
            var step = new ProcessStep(Guid.NewGuid(), Guid.NewGuid(), "lab", node, 2, journal.Id, 3, service,
                AgentProtocol.Patch, Guid.NewGuid(), ProcessAction.Restart, DateTimeOffset.UtcNow.AddSeconds(15).ToUnixTimeMilliseconds());
            var request = new ProcessRequest(session.ServerEpoch, session.SessionId, step);
            var calls = 0;
            var identity = Guid.NewGuid();
            Task<(ProcessOutcome, Guid?)> Change(ProcessStep s, CancellationToken _)
            {
                calls++;
                return Task.FromResult((ProcessOutcome.Applied, (Guid?)identity));
            }
            Assert.Equal(ProcessOutcome.Missing, (await journal.Control(session, request, null, default)).Outcome);
            foreach (var wrong in new[] { step with { RegisteredId = Guid.NewGuid() }, step with { Address = 513 },
                step with { JournalId = Guid.NewGuid() }, step with { InventoryRevision = 1 }, step with { NodeId = Guid.NewGuid() },
                step with { BindingRevision = 1 }, step with { Action = (ProcessAction)1000 } })
                await Assert.ThrowsAsync<InvalidDataException>(() => journal.Control(session, request with { Step = wrong }, Change, default));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                journal.Control(session with { AllowProcessControl = false }, request, Change, default));
            Assert.Equal(ProcessOutcome.Expired, (await journal.Control(session, request with { Step = step with { StartByUtcMs = 1 } }, Change, default)).Outcome);
            Assert.Equal(0, calls);
            var first = await journal.Control(session, request, Change, default);
            Assert.Equal(ProcessOutcome.Applied, first.Outcome);
            journal = new(dir.FullName, "lab", node, TimeProvider.System, false);
            Assert.Equal(first, await journal.Control(session, request, Change, default));
            Assert.Equal(ProcessOutcome.Conflict, (await journal.Control(session, request with { Step = step with { Action = ProcessAction.Stop } }, Change, default)).Outcome);
            Assert.Equal(ProcessOutcome.Conflict, (await journal.Control(session, request with { Step = step with { StepId = Guid.NewGuid() } }, Change, default)).Outcome);
            session = session with { SessionId = Guid.NewGuid() };
            await Assert.ThrowsAsync<InvalidDataException>(() => journal.Control(session, request, Change, default));
            request = request with { SessionId = session.SessionId };
            Assert.Equal(identity, (await journal.Control(session, request, null, default)).NewIdentity);
            request = request with { Step = step with { StepId = Guid.NewGuid(), OperationId = Guid.NewGuid() } };
            var lost = await journal.Control(session, request, (_, _) => throw new IOException(), default);
            Assert.Equal(ProcessOutcome.Unknown, lost.Outcome);
            Assert.Equal(lost, await journal.Control(session, request, Change, default));
            Assert.Equal(1, calls);
        }
        finally { dir.Delete(true); }
    }
}
