using System.Text.Json;
using FourOpen.Agent.Contracts;
using FourOpen.Orchestrator.Planning;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host;

// Plans live only on the originating operator connection. Accepted work and the reservation
// survive a restart and are entirely separate from the local process dispatcher.
public sealed partial class AgentControls(IDbContextFactory<ControlDb> factory, AccessPolicy policy, Accounts accounts, TimeProvider clock)
{
    private sealed record PreviewEntry(string Connection, Operator Owner, ServiceActionPlan Plan,
        AgentSessions.ProbeTarget Channel, long Revision, uint Address);
    private readonly Dictionary<Guid, PreviewEntry> _plans = [];
    private readonly Lock _gate = new();

    private static Reply<T> Fail<T>(Guid id, string code) where T : class => new(id, null, new(code));
    private static Operation Receipt(AgentOperation row) => new(row.OperationId, row.State, null, row.Reason);
    private static ServiceActionPlan Plan(AgentOperation row) => JsonSerializer.Deserialize<ServiceActionPlan>(row.Plan)!;

    private bool Authorized(AgentRuntime node, Operator op, byte group, string action) =>
        node.Options.EnableControl && policy.Can(op, AccessPolicy.Read) && policy.CanUseNode(op, node.Options.NodeId) &&
        policy.Can(op, AccessPolicy.AgentControl) && policy.Can(op, AccessPolicy.Operations) &&
        policy.AllowsServiceGroup(op, group) && (IsSetting(action) ?
            node.Options.EnableAutomation && policy.Can(op, AccessPolicy.AgentAutomation) && policy.Can(op, AccessPolicy.Start) :
            action is "Start" or "Stop" or "Restart" && policy.CanService(op, action));

    private PreviewEntry? Capture(AgentRuntime node, string connection, Operator op, ServiceActionQuery q, out string error)
    {
        error = "Forbidden";
        if (q.Agent != node.Choice.Target || q.Enabled.HasValue != IsSetting(q.Action) || node.Current is not { } view ||
            view.Services.SingleOrDefault(x => x.Id == q.ServiceId) is not { } service ||
            !Authorized(node, op, service.GroupId, q.Action)) return null;
        var now = clock.GetUtcNow();
        error = "MonitoringStale";
        if (view.Latest.CapturedAtUtc is not { } at || !OperationImpact.IsFresh(at, now)) return null;
        error = "UnverifiedProcess";
        var address = service.TypeId == (byte)InstanceServiceKind.Patch ? AgentProtocol.Patch : service.Id;
        if (node.Sessions.CurrentControlTarget(address) is not { } target ||
            service.Binding is not { Driver: ServiceDriver.Agent } binding || !binding.Supports(q.Action) ||
            binding.NodeId != q.Agent.NodeId || binding.RegisteredId != q.RegisteredId ||
            binding.RegisteredId != target.Reading.RegisteredId || binding.ProcessIdentity != target.Reading.InstanceIdentity)
            return null;
        bool start = q.Action == "Start";
        error = start ? "NotStopped" : "UnverifiedProcess";
        if (IsSetting(q.Action))
        {
            if (service.Automation == null) return null;
            error = "Unchanged";
            if ((q.Action == "Maintenance" ? service.Automation.Maintenance : service.Automation.Recovery) == q.Enabled)
                return null;
        }
        else if (target.Reading.State != (start ? ObservedState.Stopped : ObservedState.Running) ||
            start && service.LinkState == "Connected") return null;

        var kind = (InstanceServiceKind)service.TypeId;
        if (kind == InstanceServiceKind.Map && q.Action is "Start" or "Restart")
        {
            error = "WorldUnavailable";
            var world = view.Services.SingleOrDefault(s => s.GroupId == service.GroupId && s.TypeId == (byte)InstanceServiceKind.World);
            if (world == null || node.Sessions.CurrentControlTarget(world.Id)?.Reading.State != ObservedState.Running)
                return null;
        }

        // Include dependent Maps in a World interruption preview, but never silently stop them.
        var targets = new List<ServiceActionTarget>();
        foreach (var member in view.Services.Where(s => s.Id == service.Id ||
            q.Action is "Stop" or "Restart" && kind == InstanceServiceKind.World && s.GroupId == service.GroupId && s.TypeId == (byte)InstanceServiceKind.Map)
            .OrderByDescending(s => s.Id == service.Id).ThenBy(s => s.Id))
        {
            error = "UnverifiedProcess";
            if (member.Binding is not { Driver: ServiceDriver.Agent, RegisteredId: Guid registered, ProcessIdentity: Guid identity } ||
                node.Sessions.CurrentControlTarget(member.Id == service.Id ? address : member.Id) is not { } observed ||
                observed.Reading.RegisteredId != registered || observed.Reading.InstanceIdentity != identity) return null;
            var sample = view.Latest.Services.SingleOrDefault(s => s.ServiceId == member.Id);
            var fresh = member.LinkState == "Connected" && sample != null && member.LinkGeneration is > 0 &&
                sample.LinkGeneration == member.LinkGeneration && OperationImpact.IsFresh(sample.ReceivedAt, now);
            targets.Add(new(member.Id, member.Name, member.GroupId, member.StatusCode, false, false, false,
                member.LinkState == "Connected", member.LinkGeneration ?? 0, registered, identity,
                fresh && member.Activity == ServiceActivity.Players ? sample!.Users : null, fresh ? sample!.ReceivedAt : null)
                { Activity = member.Activity, Connections = fresh && member.Activity == ServiceActivity.Connections ? sample!.Sessions : null });
        }
        var plan = new ServiceActionPlan(Guid.NewGuid(), view.Cursor.ServerEpoch, now.AddSeconds(30), service.Id,
            q.Action, q.Enabled, view.AutoStart, false, targets.ToArray(), start || IsSetting(q.Action) ? 0 : 55)
            { Agent = q.Agent, Automation = service.Automation };
        return new(connection, op, plan, target.Channel, target.InventoryRevision, address);
    }

    private bool Matches(AgentRuntime node, Operator op, ServiceActionPlan plan, Guid session, long revision,
        long binding, Guid journal)
    {
        var current = Capture(node, "", op, new(Guid.NewGuid(), plan.ServiceId, plan.Action, plan.Enabled)
            { Agent = plan.Agent, RegisteredId = plan.Targets[0].Lifecycle }, out _);
        return current != null && current.Channel.SessionId == session && current.Channel.Revision == binding &&
            current.Channel.JournalId == journal && current.Revision == revision && PlanGuard.Matches(plan, current.Plan);
    }

    internal async Task<Reply<ServiceActionPlan>> Preview(AgentRuntime node, string connection, Operator op,
        ServiceActionQuery query, CancellationToken token)
    {
        var id = query.RequestId;
        var entry = Capture(node, connection, op, query, out var error);
        if (entry == null) return Fail<ServiceActionPlan>(id, error);
        await using var db = await factory.CreateDbContextAsync(token);
        if (await db.AgentOperations.AsNoTracking().SingleOrDefaultAsync(r => r.ActiveNode == node.Options.NodeId, token) is { } active)
            return Fail<ServiceActionPlan>(id, active.State == OperationStates.Unknown ? "ReviewRequired" : "Busy");
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            foreach (var key in _plans.Where(p => p.Value.Plan.ExpiresUtc <= now || p.Value.Connection == connection)
                         .Select(p => p.Key).ToArray()) _plans.Remove(key);
            if (_plans.Count >= 1024) return Fail<ServiceActionPlan>(id, "Busy");
            _plans.Add(entry.Plan.PlanId, entry);
        }
        return new(id, entry.Plan, null);
    }

    internal async Task<Reply<Operation>> Submit(AgentRuntime node, string connection, Operator op,
        ConfirmServiceAction command, CancellationToken token)
    {
        var id = command.RequestId;
        if (command.OperationId == Guid.Empty || command.PlanId == Guid.Empty) return Fail<Operation>(id, "InvalidRequest");
        await using var db = await factory.CreateDbContextAsync(token);
        if (await db.AgentOperations.AsNoTracking().SingleOrDefaultAsync(x => x.OperationId == command.OperationId, token) is { } prior)
            return prior.PlanId == command.PlanId && CanRead(node, op, prior)
                ? new(id, Receipt(prior), null) : Fail<Operation>(id, "Conflict");
        PreviewEntry entry;
        lock (_gate)
        {
            if (!_plans.TryGetValue(command.PlanId, out var existing) || existing.Connection != connection ||
                existing.Owner != op || existing.Plan.Agent != node.Choice.Target) return Fail<Operation>(id, "InvalidPlan");
            entry = existing;
            _plans.Remove(command.PlanId);
        }

        return await Accept(db, node, op, entry, command, token);
    }

    private async Task<Reply<Operation>> Accept(ControlDb db, AgentRuntime node, Operator op, PreviewEntry entry,
        ConfirmServiceAction command, CancellationToken token)
    {
        var id = command.RequestId;
        var plan = entry.Plan;
        var channel = entry.Channel;
        var now = clock.GetUtcNow();
        if (plan.ExpiresUtc <= now) return Fail<Operation>(id, "PlanExpired");
        if (!Authorized(node, op, plan.Targets[0].GroupId, plan.Action)) return Fail<Operation>(id, "Forbidden");
        if (!Matches(node, op, plan, channel.SessionId, entry.Revision, channel.Revision, channel.JournalId))
            return Fail<Operation>(id, "TargetChanged");

        // The policy version, manual stop override, attempt budget and node reservation commit together.
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
        if (await db.AgentOperations.AnyAsync(x => x.ActiveNode == node.Options.NodeId, token))
            return Fail<Operation>(id, "Busy");
        var target = plan.Targets[0];
        var setting = IsSetting(plan.Action);
        var binding = await CheckBinding(db, node, node.Options.EnvironmentId, node.Options.NodeId, channel.Revision,
            channel.JournalId, entry.Revision, target.Lifecycle, token);
        if (binding == null) return Fail<Operation>(id, "TargetChanged");
        binding.PinnedJournalId ??= channel.JournalId;
        if ((node.Options.EnableAutomation || plan.Action == "Stop") &&
            !await UpdatePolicy(db, node, entry, op, now, token)) return Fail<Operation>(id, "TargetChanged");

        ProcessStep? step = setting ? null : new ProcessStep(command.OperationId, Guid.NewGuid(), node.Options.EnvironmentId,
            node.Options.NodeId, channel.Revision, channel.JournalId, entry.Revision, target.Lifecycle, entry.Address,
            target.ProcessIdentity!.Value, Enum.Parse<ProcessAction>(plan.Action),
            Math.Min(now.AddSeconds(15).ToUnixTimeMilliseconds(), plan.ExpiresUtc.ToUnixTimeMilliseconds()));
        var row = new AgentOperation
        {
            OperationId = command.OperationId, OperatorId = op.Id, Role = op.Role, Stamp = op.Stamp,
            EnvironmentId = node.Options.EnvironmentId, PatchId = node.Options.ServiceId,
            GroupId = target.GroupId, Action = plan.Automatic ? "AutoRecovery" : plan.Action,
            Targets = plan.Targets.Select(t => new AgentOperationTarget { ServiceId = t.ServiceId }).ToList(),
            ActiveNode = setting ? null : node.Options.NodeId, NodeId = node.Options.NodeId, AgentSession = channel.SessionId,
            PlanId = plan.PlanId, AcceptedMs = now.ToUnixTimeMilliseconds(),
            State = setting ? OperationStates.Applied : OperationStates.Accepted,
            FinishedMs = setting ? now.ToUnixTimeMilliseconds() : null,
            Step = step == null ? "" : JsonSerializer.Serialize(step),
            Plan = JsonSerializer.Serialize(step == null ? plan : plan with
                { PlannedSteps = [new(step.StepId, plan.ServiceId, plan.Action)] })
        };
        db.AgentOperations.Add(row);
        db.Audit.Add(new(op.Id, $"Agent.{row.Action}/{row.NodeId:N}/{plan.ServiceId}",
            setting ? plan.Enabled == true ? "Enabled" : "Disabled" : row.State, id, row.OperationId));
        try
        {
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);
        }
        catch (DbUpdateConcurrencyException) { return Fail<Operation>(id, "TargetChanged"); }
        catch (DbUpdateException)
        {
            await tx.RollbackAsync(token);
            if (await db.AgentOperations.AnyAsync(x => x.ActiveNode == row.NodeId, token))
                return Fail<Operation>(id, "Busy");
            throw;
        }
        return new(id, Receipt(row), null);
    }

    private bool CanRead(AgentRuntime node, Operator op, AgentOperation row) =>
        row.OperatorId == op.Id && row.NodeId == node.Options.NodeId && policy.CanUseNode(op, row.NodeId) &&
        policy.Can(op, AccessPolicy.Operations) && Plan(row) is { } plan && plan.Agent == node.Choice.Target &&
        policy.AllowsServiceGroup(op, plan.Targets[0].GroupId);

    internal async Task<Reply<ServiceActionReport>> Report(AgentRuntime node, Operator op, OperationQuery query, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var row = await db.AgentOperations.AsNoTracking().SingleOrDefaultAsync(r => r.OperationId == query.OperationId, token);
        if (row == null || !CanRead(node, op, row)) return Fail<ServiceActionReport>(query.RequestId, "NotFound");
        var plan = Plan(row);
        if (IsSetting(plan.Action))
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(row.AcceptedMs);
            return new(query.RequestId, new(Receipt(row), plan, at, plan.ExpiresUtc, at,
                [new(plan.ServiceId, plan.Action, true, true)]) { CompletedUtc = at, InstanceReserved = false }, null);
        }
        var step = JsonSerializer.Deserialize<ProcessStep>(row.Step)!;
        ServiceActionStep[] effects = row.IssuedMs != null && row.State is OperationStates.Applied or OperationStates.Rejected
            ? [new(plan.ServiceId, plan.Action, row.State == OperationStates.Applied, null) { StepId = step.StepId }] : [];
        var evidence = row.State == OperationStates.Applied
            ? await db.AgentVerifications.AsNoTracking().SingleOrDefaultAsync(v => v.OperationId == row.OperationId, token) : null;
        return new(query.RequestId, new(Receipt(row), plan, DateTimeOffset.FromUnixTimeMilliseconds(row.AcceptedMs),
            DateTimeOffset.FromUnixTimeMilliseconds(step.StartByUtcMs),
            row.IssuedMs is long issued ? DateTimeOffset.FromUnixTimeMilliseconds(issued) : null, effects)
        {
            CompletedUtc = row.FinishedMs is long end ? DateTimeOffset.FromUnixTimeMilliseconds(end) : null,
            ResultProcessIdentity = evidence?.ResultIdentity,
            InstanceReserved = row.ActiveNode.HasValue,
            Verification = evidence?.Evidence == null ? null : JsonSerializer.Deserialize<ServiceVerificationResult>(evidence.Evidence)
        }, null);
    }

    private static Task<AgentBinding?> CheckBinding(ControlDb db, AgentRuntime node, ProcessStep step, CancellationToken token) =>
        CheckBinding(db, node, step.EnvironmentId, step.NodeId, step.BindingRevision, step.JournalId, step.InventoryRevision, step.RegisteredId, token);

    private static async Task<AgentBinding?> CheckBinding(ControlDb db, AgentRuntime node, string environment, Guid nodeId,
        long revision, Guid journal, long inventory, Guid registration, CancellationToken token)
    {
        if (nodeId != node.Options.NodeId || environment != node.Options.EnvironmentId) return null;
        var binding = await db.AgentBindings.SingleOrDefaultAsync(b => b.EnvironmentId == environment &&
            b.ServiceId == node.Options.ServiceId, token);
        if (binding?.Fingerprint == null || binding.NodeId != nodeId || binding.Revision != revision ||
            binding.PinnedJournalId is Guid pinned && pinned != journal ||
            await db.AgentProbes.AnyAsync(r => r.NodeId == nodeId && r.EnvironmentId == environment &&
                r.BindingRevision == revision && r.JournalId != null && r.JournalId != journal, token) ||
            !await db.Instances.AnyAsync(i => i.NodeId == nodeId && i.EnvironmentId == environment &&
                i.Revision == inventory && i.Services.Any(s => s.Id == registration && s.Active), token))
            return null;
        return binding;
    }

    private async Task Finish(ControlDb db, AgentOperation row, string state, string? reason, CancellationToken token)
    {
        if (row.State == state) return;
        row.State = state;
        row.Reason = reason;
        if (state != OperationStates.Unknown)
        {
            row.ActiveNode = null;
            row.FinishedMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
        }
        db.Audit.Add(new(row.OperatorId, $"Agent.Result/{row.NodeId:N}", reason ?? state, row.PlanId, row.OperationId));
        await db.SaveChangesAsync(token);
    }

    internal async Task ProcessNext(AgentRuntime node,
        Func<string, string, ProcessRequest, CancellationToken, Task<ProcessReply>> invoke, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var row = await db.AgentOperations.SingleOrDefaultAsync(r => r.ActiveNode == node.Options.NodeId, token);
        if (row == null)
        {
            if (node.Options.EnableAutomation) await RefreshAutomation(db, node, token);
            return;
        }
        if (row.State == OperationStates.Unknown && node.Options.EnableAutomation)
            await RefreshAutomation(db, node, token, blocked: true);
        var step = JsonSerializer.Deserialize<ProcessStep>(row.Step)!;
        var plan = Plan(row);
        var op = new Operator(row.OperatorId, row.Role, row.Stamp);
        var first = row.IssuedMs == null;
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var target = node.Sessions.CurrentControlTarget(step.Address, resultOnly: !first);
        var channel = target?.Channel;
        var valid = channel != null && channel.Revision == step.BindingRevision && channel.JournalId == step.JournalId &&
            target!.InventoryRevision == step.InventoryRevision && target.Reading.RegisteredId == step.RegisteredId &&
            await CheckBinding(db, node, step, token) != null;
        if (first)
        {
            string? rejection = now >= step.StartByUtcMs ? "PlanExpired" :
                !Authorized(node, op, plan.Targets[0].GroupId, plan.Action) || !await accounts.IsCurrent(op, token) ? "Forbidden" :
                !valid || plan.Automatic && !await StillAllowed(db, node, op, plan, step, token) ||
                !Matches(node, op, plan, row.AgentSession, step.InventoryRevision, step.BindingRevision, step.JournalId)
                    ? "TargetChanged" : null;
            if (rejection != null)
            {
                await Finish(db, row, OperationStates.Rejected, rejection, token);
                return;
            }
            // Persist before sending. A second worker loses the optimistic concurrency race.
            var before = node.Current!;
            var service = before.Services.Single(s => s.Id == plan.ServiceId);
            var scope = ServiceVerificationPolicy.Capture(service, before.Services,
                before.Latest.Services.ToDictionary(s => s.ServiceId), DateTimeOffset.FromUnixTimeMilliseconds(now));
            db.AgentVerifications.Add(new()
            {
                NodeId = row.NodeId, OperationId = row.OperationId, Scope = JsonSerializer.Serialize(scope)
            });
            row.IssuedMs = now;
            db.Audit.Add(new(row.OperatorId, $"Agent.Dispatch/{row.NodeId:N}", "Issued", step.StepId, row.OperationId));
            await db.SaveChangesAsync(token);
            if (plan.Automatic && !await StillAllowed(db, node, op, plan, step, token) ||
                clock.GetUtcNow().ToUnixTimeMilliseconds() >= step.StartByUtcMs ||
                !Matches(node, op, plan, row.AgentSession, step.InventoryRevision, step.BindingRevision, step.JournalId))
            {
                await Finish(db, row, OperationStates.Rejected, "TargetChanged", token);
                return;
            }
        }
        else
        {
            if (now >= step.StartByUtcMs + 60000)
                await Finish(db, row, OperationStates.Unknown, "ReviewRequired", token);
            if (!valid) return;
        }
        if (node.Current is not { } current) return;
        var request = new ProcessRequest(current.Cursor.ServerEpoch, channel!.SessionId, step);
        var method = first ? nameof(IAgentProcessControl.ExecuteProcess) : nameof(IAgentProcessControl.ReadProcessResult);
        var reply = await invoke(channel.Connection, method, request, token);
        // The reply may arrive much later, after a reconnect or a changed inventory.
        await using var verify = await factory.CreateDbContextAsync(token);
        if (reply?.Request != request || node.Sessions.CurrentControlTarget(step.Address, true)?.Channel != channel ||
            await CheckBinding(verify, node, step, token) == null)
            return;
        // A missing or unfinished record never proves that an external effect did not happen.
        switch (reply.Outcome)
        {
            case ProcessOutcome.Applied when reply.NewIdentity is Guid id && id != Guid.Empty && id != step.ProcessIdentity:
                // Save the identity and pending observation atomically with the receipt. In-flight legacy
                // commands can lack a scope and must never acquire one from later inventory.
                var record = await db.AgentVerifications.FindAsync([row.OperationId], token);
                if (record != null)
                {
                    record.ResultIdentity = id;
                    Record(record, new(row.OperationId, plan.ServiceId, ServiceReadiness.Pending, [], clock.GetUtcNow()));
                }
                await Finish(db, row, OperationStates.Applied, null, token);
                break;
            case ProcessOutcome.Rejected:
            case ProcessOutcome.Expired:
                await Finish(db, row, OperationStates.Rejected,
                    reply.Outcome == ProcessOutcome.Expired ? "PlanExpired" : "TargetChanged", token);
                break;
            case ProcessOutcome.Missing:
            case ProcessOutcome.InProgress:
                break;
            default:
                await Finish(db, row, OperationStates.Unknown, "ReviewRequired", token);
                break;
        }
    }

    internal static async Task ReleaseChecked(ControlDb db, Guid node, Guid actor, Guid operation, DateTimeOffset now)
    {
        var row = await db.AgentOperations.SingleOrDefaultAsync(r => r.OperationId == operation &&
            r.OperatorId == actor && r.NodeId == node && r.ActiveNode == node);
        // Also allow offline reconciliation when the listener was disabled with a pending operation.
        if (row == null || row.AcceptedMs > now.AddSeconds(-90).ToUnixTimeMilliseconds() ||
            row.State is not (OperationStates.Unknown or OperationStates.Accepted))
            throw new InvalidOperationException("No matching reservation older than 90 seconds.");
        row.ActiveNode = null;
        row.State = OperationStates.Unknown;
        row.Reason = "ManuallyReviewed";
        row.FinishedMs = now.ToUnixTimeMilliseconds();
        db.Audit.Add(new(actor, $"Agent.Release/{node:N}", row.Reason, row.PlanId, operation));
        await db.SaveChangesAsync();
    }

    internal Task Run(AgentRuntime node, IHubContext<AgentHub> hub, ILogger log, CancellationToken token) =>
        Task.WhenAll(Dispatch(node, hub, log, token), VerifyPending(node, log, token));

    private async Task Dispatch(AgentRuntime node, IHubContext<AgentHub> hub, ILogger log, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(token))
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(62));
                await ProcessNext(node, (connection, method, request, ct) =>
                    hub.Clients.Client(connection).InvokeAsync<ProcessReply>(method, request, ct), limit.Token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                log.LogWarning("Agent action pending verification on {NodeId} ({Reason})", node.Options.NodeId, ex.GetType().Name);
            }
        }
    }
}
