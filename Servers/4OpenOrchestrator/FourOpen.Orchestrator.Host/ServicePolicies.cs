using Microsoft.Extensions.Options;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Orchestrator.Host;

public sealed class PolicyOptions
{
    public List<DependencyRule> Rules { get; set; } = [];
    public uint[] Maintenance { get; set; } = [];
}

public sealed record DependencyRule(uint ServiceId, uint TargetId, DependencyKind Kind);

// Static configuration only. A bad graph must never prevent unrelated groups from being evaluated.
internal sealed class DependencyGraph
{
    private readonly ILookup<uint, DependencyRule> _rules;
    private readonly HashSet<uint> _cycles = [];
    private readonly HashSet<DependencyRule> _cycleEdges = [];
    internal readonly HashSet<uint> Maintenance;

    public DependencyGraph(PolicyOptions options)
    {
        if (options.Rules.Count > 1024 || options.Maintenance.Length > 1024 || options.Maintenance.Contains(0u))
            throw new InvalidOperationException("Invalid ServicePolicies size or maintenance ID.");
        var rules = new HashSet<DependencyRule>();
        foreach (var r in options.Rules)
        {
            if (r.ServiceId == 0 || r.TargetId == 0 || !Enum.IsDefined(r.Kind) || r.Kind == DependencyKind.WorldRestart)
                throw new InvalidOperationException("Invalid ServicePolicies rule. Use nonzero service IDs and a supported kind.");
            if (r.Kind == DependencyKind.Before) rules.Add(new(r.TargetId, r.ServiceId, DependencyKind.After));
            else rules.Add(r);
            if (r.Kind == DependencyKind.ConflictsWith) rules.Add(new(r.TargetId, r.ServiceId, r.Kind));
        }
        Maintenance = options.Maintenance.ToHashSet();
        _rules = rules.OrderBy(x => x.TargetId).ThenBy(x => x.Kind).ToLookup(r => r.ServiceId);
        Sources = _rules.Select(g => g.Key).Concat(Maintenance).Distinct().Order().ToArray();
        // Reachability back to the source identifies only members of actual startup cycles.
        foreach (var source in Sources)
        {
            var pending = new Stack<uint>();
            var seen = new HashSet<uint>();
            pending.Push(source);
            while (pending.TryPop(out var id))
            {
                if (!seen.Add(id)) continue;
                foreach (var edge in _rules[id].Where(r => Startup(r.Kind)))
                {
                    if (edge.TargetId == source)
                    {
                        _cycles.Add(source);
                        _cycleEdges.Add(edge);
                    }
                    else pending.Push(edge.TargetId);
                }
            }
        }

        // Calculate target-first order once. Cyclic services can be assessed independently.
        var visited = new HashSet<uint>();
        var order = new List<uint>();
        var stack = new Stack<(uint Id, bool Finish)>();
        foreach (var source in Sources)
        {
            stack.Push((source, false));
            while (stack.TryPop(out var item))
            {
                if (item.Finish) { order.Add(item.Id); continue; }
                if (!visited.Add(item.Id)) continue;
                stack.Push((item.Id, true));
                if (!Cyclic(item.Id))
                    foreach (var rule in _rules[item.Id])
                        if (Startup(rule.Kind)) stack.Push((rule.TargetId, false));
            }
        }
        EvaluationOrder = order.ToArray();
    }

    internal uint[] EvaluationOrder { get; }
    internal static bool Startup(DependencyKind kind) =>
        kind is DependencyKind.Requires or DependencyKind.After or DependencyKind.RequiresHealthy;
    internal uint[] Sources { get; }
    internal IEnumerable<DependencyRule> From(uint id) => _rules[id];
    internal bool Cyclic(uint id) => _cycles.Contains(id);
    internal bool InCycle(DependencyRule rule) => _cycleEdges.Contains(rule);
}

internal readonly record struct ProcessObservation(bool Busy, bool CoolingDown);

// Deliberately has no controller, command bus, store or mailbox. It only inspects one captured snapshot.
public sealed class ServicePolicyEvaluator(IOptions<PolicyOptions> options)
{
    private readonly DependencyGraph _graph = new(options.Value);

    internal PolicyObservation Evaluate(Snapshot frame, IReadOnlyDictionary<uint, ProcessObservation> processes)
    {
        var services = frame.Services.ToDictionary(x => x.Id);
        var samples = frame.Latest.Services.ToDictionary(x => x.ServiceId);
        var worlds = frame.Services.Where(x => x.TypeId == Proto.SVRGRP_WORLDSVR && ServiceBinding.Resolve(x).Driver == ServiceDriver.Local)
            .ToLookup(x => x.GroupId);
        var captured = frame.Latest.CapturedAtUtc;
        bool fresh = captured is { } time && frame.Latest.LastMonitorCycleUtc is { } cycle &&
            cycle <= time && time - cycle < TimeSpan.FromSeconds(5);
        var status = frame.Services.ToDictionary(x => x.Id, x => Monitor(x, samples.GetValueOrDefault(x.Id), captured));
        var evaluated = new Dictionary<uint, ServiceAdvice>();

        ServiceAdvice Assess(Service service)
        {
            uint id = service.Id;
            if (evaluated.TryGetValue(id, out var known)) return known;
            bool managed = ServiceBinding.Resolve(service).Driver is ServiceDriver.Local or ServiceDriver.Docker;
            bool stopped = managed && service.StatusCode == Proto.SvcStopped;
            var checks = new List<DependencyCheck>();
            var process = processes.GetValueOrDefault(id);
            foreach (var rule in _graph.From(id))
            {
                var target = services.GetValueOrDefault(rule.TargetId);
                var state = target == null ? CheckState.Missing :
                    rule.Kind == DependencyKind.StopWith ? CheckState.Informational :
                    !fresh ? CheckState.Unknown :
                    _graph.InCycle(rule) ? CheckState.Cycle :
                    rule.Kind == DependencyKind.After && !stopped ? CheckState.Informational :
                    processes.GetValueOrDefault(target.Id).Busy ? CheckState.Unknown :
                    rule.Kind == DependencyKind.RequiresRegistration
                        ? Registration(service, target, samples.GetValueOrDefault(target.Id), captured)
                        : Check(rule.Kind, target, status[target.Id]);
                // A registration is direct evidence. Other dependencies cannot change that fact.
                if (state == CheckState.Satisfied && rule.Kind != DependencyKind.RequiresRegistration &&
                    DependencyGraph.Startup(rule.Kind) && !_graph.Cyclic(id) &&
                    target != null && (stopped || rule.Kind != DependencyKind.After))
                {
                    var upstream = evaluated[target.Id];
                    if (upstream.Recommendation is Recommendation.Blocked or Recommendation.Maintenance ||
                        upstream.Checks.Any(x => Required(x.Kind) && x.State is CheckState.Unmet or CheckState.Missing or CheckState.Cycle))
                        state = CheckState.Unmet;
                    else if (upstream.Checks.Any(x => Required(x.Kind) && x.State == CheckState.Unknown))
                        state = CheckState.Unknown;
                }
                checks.Add(new(rule.TargetId, rule.Kind, state));
            }
            if (ServiceBinding.Resolve(service).Driver == ServiceDriver.Local && service.TypeId != Proto.SVRGRP_WORLDSVR)
                foreach (var world in worlds[service.GroupId])
                    checks.Add(new(world.Id, DependencyKind.WorldRestart, !fresh ? CheckState.Unknown :
                        world.RestartEnabled switch { true => CheckState.Satisfied, false => CheckState.Unmet, _ => CheckState.Unknown }));

            ServiceAdvice Result(Recommendation action, PolicyReason reason) =>
                evaluated[id] = new(id, action, reason, checks.ToArray());

            if (!fresh) return Result(Recommendation.Unknown, PolicyReason.Stale);
            if (_graph.Maintenance.Contains(id)) return Result(Recommendation.Maintenance, PolicyReason.Maintenance);
            if (_graph.Cyclic(id)) return Result(Recommendation.Blocked, PolicyReason.Cycle);
            if (service.RestartPersisted == false) return Result(Recommendation.RepairSetting, PolicyReason.RestartNotSaved);
            if (process.Busy || managed && service.StatusCode is Proto.SvcStartPending or Proto.SvcStopPending)
                return Result(Recommendation.Wait, PolicyReason.InProgress);
            if (stopped && service.LinkState == "Connected")
                return Result(Recommendation.CheckService, PolicyReason.ConnectedWhileStopped);
            if (stopped && service.LinkState != "Disconnected")
                return Result(Recommendation.Unknown, PolicyReason.MissingResponse);
            if (stopped && checks.Any(x => x.Kind == DependencyKind.WorldRestart && x.State == CheckState.Unknown))
                return Result(Recommendation.Wait, PolicyReason.DependencyUnknown);
            if (stopped && checks.Any(x => x.Kind == DependencyKind.WorldRestart && x.State == CheckState.Unmet))
                return Result(Recommendation.Blocked, PolicyReason.WorldRestartDisabled);
            if (checks.Any(x => Required(x.Kind) && x.State is CheckState.Unmet or CheckState.Missing or CheckState.Cycle))
                return Result(stopped ? Recommendation.Blocked : Recommendation.Degraded, PolicyReason.Dependency);
            if (checks.Any(x => Required(x.Kind) && x.State == CheckState.Unknown))
                return Result(stopped ? Recommendation.Wait : Recommendation.Unknown, PolicyReason.DependencyUnknown);
            if (stopped)
            {
                if (ServiceBinding.Resolve(service).Driver == ServiceDriver.Docker) return Result(Recommendation.Observe, PolicyReason.None);
                if (!frame.AutoStart.Enabled) return Result(Recommendation.Observe, PolicyReason.AutoStartOff);
                if (service.RestartEnabled != true) return Result(Recommendation.Observe, PolicyReason.RestartOff);
                if (process.CoolingDown) return Result(Recommendation.Wait, PolicyReason.Cooldown);
                return Result(Recommendation.WouldStart, PolicyReason.None);
            }
            if (managed && service.StatusCode != Proto.SvcRunning)
                return Result(Recommendation.Unknown, PolicyReason.UnverifiedProcess);
            if (status[id] is PolicyReason.Disconnected or PolicyReason.Timeout)
                return Result(Recommendation.CheckService, status[id]);
            if (status[id] != PolicyReason.None) return Result(Recommendation.Unknown, status[id]);
            if (checks.Any(x => x.Kind == DependencyKind.Wants && x.State != CheckState.Satisfied))
                return Result(Recommendation.Degraded, PolicyReason.Dependency);
            return Result(Recommendation.Observe, managed ? PolicyReason.None : PolicyReason.MonitorOnly);
        }
        foreach (var id in _graph.EvaluationOrder)
            if (services.TryGetValue(id, out var service)) Assess(service);
        return new(frame.Cursor.Sequence, frame.Services.Select(Assess).ToArray(),
            _graph.Sources.Where(id => !services.ContainsKey(id)).ToArray());
    }

    private static bool Required(DependencyKind kind) =>
        kind is not (DependencyKind.Wants or DependencyKind.StopWith or DependencyKind.WorldRestart);

    private static CheckState Registration(Service map, Service world, ServiceSample? sample, DateTimeOffset? now)
    {
        if (map.TypeId != Proto.SVRGRP_MAPSVR || world.TypeId != Proto.SVRGRP_WORLDSVR ||
            map.GroupId != world.GroupId || now == null ||
            !WorldRegistration.IsCurrent(world, sample, now.Value, map.ConnectedAtUtc)) return CheckState.Unknown;
        return sample!.RegisteredMaps!.Any(m => m.InstanceId == map.InstanceId) ? CheckState.Satisfied : CheckState.Unmet;
    }

    private CheckState Check(DependencyKind kind, Service target, PolicyReason response)
    {
        bool managed = ServiceBinding.Resolve(target).Driver is ServiceDriver.Local or ServiceDriver.Docker;
        bool running = managed && target.StatusCode == Proto.SvcRunning;
        bool off = managed && target.StatusCode == Proto.SvcStopped && target.LinkState == "Disconnected";
        if (kind == DependencyKind.ConflictsWith)
            return off ? CheckState.Satisfied : running || target.LinkState == "Connected" ? CheckState.Unmet : CheckState.Unknown;
        if (_graph.Maintenance.Contains(target.Id) || off) return CheckState.Unmet;
        if (managed && !running) return CheckState.Unknown;
        if (kind is DependencyKind.After or DependencyKind.Requires && running) return CheckState.Satisfied;
        return response switch
        {
            PolicyReason.None => CheckState.Satisfied,
            PolicyReason.Disconnected or PolicyReason.Timeout => CheckState.Unmet,
            _ => CheckState.Unknown
        };
    }

    private static PolicyReason Monitor(Service service, ServiceSample? sample, DateTimeOffset? now)
    {
        if (service.LinkState == "Disconnected") return PolicyReason.Disconnected;
        if (service.LinkState != "Connected" || service.LinkGeneration == null || now == null) return PolicyReason.MissingResponse;
        if (sample == null || sample.LinkGeneration != service.LinkGeneration || sample.ReceivedAt < service.ConnectedAtUtc)
            return service.ConnectedAtUtc is { } since && now.Value - since > TimeSpan.FromSeconds(60)
                ? PolicyReason.Timeout : PolicyReason.MissingResponse;
        if (sample.ReceivedAt > now.Value.AddSeconds(1)) return PolicyReason.MissingResponse;
        return now.Value - sample.ReceivedAt > TimeSpan.FromSeconds(60) ? PolicyReason.Timeout : PolicyReason.None;
    }
}
