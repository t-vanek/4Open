using FourOpen.Agent.Contracts;
using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host;

// Require continuous, independent readings from the same agent before considering a stopped process.
internal sealed class StoppedObservations
{
    private sealed record Observation(Guid Session, Guid Process, Guid Version, DateTimeOffset Since, DateTimeOffset Last);
    private readonly Dictionary<Guid, Observation> _seen = [];

    internal bool Stable(Guid registration, Guid session, Guid process, Guid version, DateTimeOffset report)
    {
        if (!_seen.TryGetValue(registration, out var before) || before.Session != session || before.Process != process ||
            before.Version != version || !OperationImpact.IsFresh(before.Last, report))
            _seen[registration] = new(session, process, version, report, report);
        else _seen[registration] = before with { Last = report };
        return report - _seen[registration].Since >= TimeSpan.FromSeconds(5);
    }

    internal void ForgetExcept(HashSet<Guid> observed)
    {
        foreach (var id in _seen.Keys.Where(id => !observed.Contains(id)).ToArray()) _seen.Remove(id);
    }
}

public sealed partial class AgentControls
{
    private static bool IsSetting(string action) => action is "Recovery" or "Maintenance";

    internal static void RecordAttempt(AgentServicePolicy rule, long now)
    {
        rule.Attempts = now - rule.LastAttemptMs >= 600_000 ? 1 : Math.Min(rule.Attempts + 1, 3);
        rule.LastAttemptMs = now;
        rule.RetryMs = now + (rule.Attempts switch { 1 => 15_000, 2 => 60_000, _ => 600_000 });
    }

    internal static bool MatchesAuthority(AgentServicePolicy rule, Operator owner, Guid journal, long binding, long inventory) =>
        rule.Recovery && !rule.Maintenance && rule.OperatorId == owner.Id && rule.Role == owner.Role &&
        rule.Stamp == owner.Stamp && rule.JournalId == journal && rule.BindingRevision == binding &&
        rule.InventoryRevision == inventory;

    private async Task<bool> UpdatePolicy(ControlDb db, AgentRuntime node, PreviewEntry entry,
        Operator op, DateTimeOffset now, CancellationToken token)
    {
        var plan = entry.Plan;
        var id = plan.Targets[0].Lifecycle;
        var rule = await db.AgentPolicies.SingleOrDefaultAsync(p => p.NodeId == node.Options.NodeId &&
            p.RegisteredId == id, token);
        if (node.Options.EnableAutomation && (rule?.Version ?? Guid.Empty) != plan.Automation?.Version) return false;
        if (plan.Automatic)
        {
            if (rule == null || rule.RetryMs > now.ToUnixTimeMilliseconds() ||
                !MatchesAuthority(rule, op, entry.Channel.JournalId, entry.Channel.Revision, entry.Revision) ||
                !Authorized(node, op, plan.Targets[0].GroupId, "Recovery")) return false;
            RecordAttempt(rule, now.ToUnixTimeMilliseconds());
            return true;
        }

        if (plan.Action == "Stop")
        {
            // A deliberate stop must not be undone by this or a later supervisor.
            if (rule?.Recovery == true)
            {
                rule.Recovery = false;
                rule.Version = Guid.NewGuid();
            }
            return true;
        }
        if (!IsSetting(plan.Action)) return true;
        if (rule == null)
        {
            rule = new() { NodeId = node.Options.NodeId, RegisteredId = id };
            db.AgentPolicies.Add(rule);
        }
        if (plan.Action == "Maintenance") rule.Maintenance = plan.Enabled!.Value;
        else
        {
            rule.Recovery = plan.Enabled!.Value;
            if (rule.Recovery)
            {
                rule.OperatorId = op.Id;
                rule.Role = op.Role;
                rule.Stamp = op.Stamp;
                rule.JournalId = entry.Channel.JournalId;
                rule.BindingRevision = entry.Channel.Revision;
                rule.InventoryRevision = entry.Revision;
            }
        }
        rule.Version = Guid.NewGuid();
        return true;
    }

    internal static bool ReadyWorld(Snapshot view, Service map, DateTimeOffset now, out Service? world)
    {
        world = view.Services.SingleOrDefault(s => s.GroupId == map.GroupId && s.TypeId == (byte)InstanceServiceKind.World);
        if (world is not { StatusCode: 4, Binding.Driver: ServiceDriver.Agent }) return false;
        if (world.LinkState == "NotConfigured") return true;
        var id = world.Id;
        return world.LinkState == "Connected" && world.LinkGeneration is > 0 &&
            view.Latest.Services.SingleOrDefault(s => s.ServiceId == id) is { } sample &&
            sample.LinkGeneration == world.LinkGeneration && OperationImpact.IsFresh(sample.ReceivedAt, now);
    }

    private static bool Dependencies(AgentRuntime node, Snapshot view, Service service,
        IReadOnlyDictionary<Guid, AgentServicePolicy> rules, DateTimeOffset now)
    {
        if (service.TypeId != (byte)InstanceServiceKind.Map) return true;
        return ReadyWorld(view, service, now, out var world) &&
            node.Sessions.CurrentControlTarget(world!.Id) is { Reading.State: ObservedState.Running } live &&
            world.Binding!.RegisteredId == live.Reading.RegisteredId && world.Binding.ProcessIdentity == live.Reading.InstanceIdentity &&
            rules.GetValueOrDefault(live.Reading.RegisteredId!.Value)?.Maintenance != true;
    }

    private async Task<bool> StillAllowed(ControlDb db, AgentRuntime node, Operator owner, ServiceActionPlan plan,
        ProcessStep step, CancellationToken token)
    {
        if (!node.Options.EnableAutomation || !Authorized(node, owner, plan.Targets[0].GroupId, "Recovery") ||
            node.Current is not { } view || view.Services.SingleOrDefault(s => s.Id == plan.ServiceId) is not { } service)
            return false;
        var rules = await db.AgentPolicies.AsNoTracking().Where(p => p.NodeId == node.Options.NodeId)
            .ToDictionaryAsync(p => p.RegisteredId, token);
        return rules.TryGetValue(step.RegisteredId, out var rule) && rule.Version == plan.Automation?.Version &&
            MatchesAuthority(rule, owner, step.JournalId, step.BindingRevision, step.InventoryRevision) &&
            Dependencies(node, view, service, rules, clock.GetUtcNow());
    }

    // One dispatcher owns each node. A recovery can only enqueue a normal Start with a new operation ID.
    private async Task RefreshAutomation(ControlDb db, AgentRuntime node, CancellationToken token, bool blocked = false)
    {
        if (node.Current is not { } view) return;
        var rules = await db.AgentPolicies.AsNoTracking().Where(p => p.NodeId == node.Options.NodeId)
            .ToDictionaryAsync(p => p.RegisteredId, token);
        var statuses = rules.ToDictionary(p => p.Key, p => new AgentAutomation(p.Value.Version,
            p.Value.Recovery, p.Value.Maintenance, blocked ? "ReviewRequired" : null));
        if (blocked)
        {
            node.Stopped.ForgetExcept([]);
            node.Automation = statuses;
            return;
        }
        var permissions = new Dictionary<Operator, bool>();
        var observed = new HashSet<Guid>();
        var now = clock.GetUtcNow();
        PreviewEntry? next = null;
        foreach (var service in view.Services.OrderBy(s => s.TypeId == (byte)InstanceServiceKind.Map).ThenBy(s => s.Id))
        {
            if (service.Binding is not { Driver: ServiceDriver.Agent, RegisteredId: Guid id, ProcessIdentity: Guid process } ||
                !rules.TryGetValue(id, out var rule)) continue;
            var state = statuses[id];
            if (!rule.Recovery || rule.Maintenance) continue;
            var owner = new Operator(rule.OperatorId, rule.Role, rule.Stamp);
            var address = service.TypeId == (byte)InstanceServiceKind.Patch ? AgentProtocol.Patch : service.Id;
            if (node.Sessions.CurrentControlTarget(address) is not { } target ||
                target.Reading.RegisteredId != id || target.Reading.InstanceIdentity != process ||
                !MatchesAuthority(rule, owner, target.Channel.JournalId, target.Channel.Revision, target.InventoryRevision) ||
                !Authorized(node, owner, service.GroupId, "Recovery"))
            {
                statuses[id] = state with { Hold = "Authorization" };
                continue;
            }
            if (service.StatusCode != 1) continue;
            var sample = view.Latest.AgentServices?.FirstOrDefault(s => s.RegisteredId == id);
            if (service.LinkState == "Connected" || sample?.LastReportUtc is not { } at ||
                !OperationImpact.IsFresh(at, now) || sample.ControllableIdentity != process ||
                target.Reading.State != ObservedState.Stopped)
            {
                statuses[id] = state with { Hold = "Unverified" };
                continue;
            }
            observed.Add(id);
            if (!node.Stopped.Stable(id, target.Channel.SessionId, process, rule.Version, at))
                statuses[id] = state with { Hold = "Confirming" };
            else if (!Dependencies(node, view, service, rules, now))
                statuses[id] = state with { Hold = "World" };
            else if (rule.RetryMs > now.ToUnixTimeMilliseconds())
                statuses[id] = state with { Hold = "Cooldown", RetryUtc = DateTimeOffset.FromUnixTimeMilliseconds(rule.RetryMs) };
            else if (next != null || service.Automation?.Version != rule.Version)
                statuses[id] = state with { Hold = "Waiting" };
            else
            {
                if (!permissions.TryGetValue(owner, out var current))
                    permissions[owner] = current = await accounts.IsCurrent(owner, token);
                if (!current)
                {
                    statuses[id] = state with { Hold = "Authorization" };
                    continue;
                }
                var query = new ServiceActionQuery(Guid.NewGuid(), service.Id, "Start")
                    { Agent = node.Choice.Target, RegisteredId = id };
                var preview = Capture(node, "", owner, query, out _);
                if (preview != null)
                    next = preview with { Plan = preview.Plan with { Automatic = true } };
                statuses[id] = state with { Hold = preview == null ? "Unverified" : "Starting" };
            }
        }
        node.Stopped.ForgetExcept(observed);
        node.Automation = statuses;
        if (next != null)
            await Accept(db, node, next.Owner, next, new(Guid.NewGuid(), Guid.NewGuid(), next.Plan.PlanId), token);
    }
}
