using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host;

public sealed partial class AgentProbes
{
    private readonly SemaphoreSlim _submissions = new(1, 1);

    private IQueryable<AgentProbe> History(ControlDb db) =>
        db.AgentProbes.AsNoTracking().Where(r => r.EnvironmentId == options.EnvironmentId && r.NodeId == options.NodeId);

    private Task<bool> Pending(ControlDb db, CancellationToken token) =>
        History(db).AnyAsync(r => r.Status == ProbeStatus.Queued || r.Status == ProbeStatus.Issued, token);

    private static AgentProbeItem Item(AgentProbe r) =>
        new(r.OperationId, r.StepId, r.Status.ToString(), r.Observation,
            DateTimeOffset.FromUnixTimeMilliseconds(r.StartByUtcMs),
            r.FinishedUtcMs is long finished ? DateTimeOffset.FromUnixTimeMilliseconds(finished) : null);

    private async Task<AgentSessions.Diagnostics> Inspect(ControlDb db, CancellationToken token)
    {
        var info = sessions.Describe();
        if (info.Node.Link != AgentLink.Live) return info;
        var binding = await Binding(db, token);
        if (binding?.Fingerprint == null || binding.NodeId != options.NodeId || binding.Revision != info.Revision)
            return info with { Journal = AgentJournalStatus.Unverified };
        if (info.JournalId is Guid id && await JournalChanged(db, binding, id, token))
            return info with { Journal = AgentJournalStatus.Changed };
        return info;
    }

    internal InfrastructureOverview GetInfrastructure()
    {
        var frame = sessions.CaptureInstance();
        return new(options.EnvironmentId, frame.Services[FourOpen.Agent.Contracts.AgentProtocol.Patch],
            frame.CapturedAtUtc, frame.Infrastructure);
    }

    internal async Task<InstanceSnapshot?> GetInstance(ControlDb db, Snapshot source, byte[]? groups, CancellationToken token)
    {
        var inventory = await InstanceRegistry.Read(db, options, token);
        if (inventory == null) return null;
        var frame = sessions.CaptureInstance();
        var view = InstanceMonitoring.Project(options, frame.Services, source);
        var measured = InstanceMonitoring.Measure(inventory, view, frame.CapturedAtUtc);
        if (groups != null)
            measured = measured with { Services = measured.Services.Where(s => groups.Contains(s.Group)).ToArray() };
        return new(measured, view.Latest.Agent!, frame.Version, source.Latest.Host, frame.CapturedAtUtc, frame.Infrastructure);
    }

    internal async Task<AgentDiagnosticsPage> Describe(ControlDb db, Guid? operation, CancellationToken token, Snapshot? source = null)
    {
        var rows = await History(db).OrderByDescending(r => r.StartByUtcMs).ThenByDescending(r => r.OperationId)
            .Take(20).ToListAsync(token);
        var match = operation is Guid id ? rows.Find(r => r.OperationId == id)
            ?? await History(db).SingleOrDefaultAsync(r => r.OperationId == id, token) : null;
        var info = await Inspect(db, token);
        var inventory = await InstanceRegistry.Read(db, options, token);
        if (inventory != null && source != null)
            inventory = InstanceMonitoring.Measure(inventory, InstanceMonitoring.Project(options, sessions, source), clock.GetUtcNow());
        return new(info.Node, info.Version, info.Journal, info.Revision, await Pending(db, token),
            rows.Select(Item).ToArray(), match == null ? null : Item(match))
        {
            Instance = inventory
        };
    }

    internal async Task<Reply<AgentProbeItem>> Submit(ControlDb db, AgentProbeRequest request,
        Guid actor, CancellationToken token)
    {
        Reply<AgentProbeItem> Reject(string code) => new(request.RequestId, null, new(code));
        if (request.OperationId == Guid.Empty || request.NodeId == Guid.Empty || request.BindingRevision <= 0)
            return Reject("InvalidRequest");
        if (request.NodeId != options.NodeId) return Reject("TargetChanged");

        await _submissions.WaitAsync(token);
        try
        {
            // Recover an accepted request even if the agent has gone offline since the commit.
            var prior = await db.AgentProbes.AsNoTracking().SingleOrDefaultAsync(r => r.OperationId == request.OperationId, token);
            if (prior != null)
                return prior.EnvironmentId == options.EnvironmentId && prior.NodeId == request.NodeId &&
                    prior.BindingRevision == request.BindingRevision ? new(request.RequestId, Item(prior), null) : Reject("OperationConflict");
            var info = await Inspect(db, token);
            if (info.Revision != request.BindingRevision) return Reject("TargetChanged");
            if (info.Journal == AgentJournalStatus.Changed) return Reject("JournalChanged");
            if (info.Node.Link != AgentLink.Live ||
                info.Journal is not (AgentJournalStatus.Readable or AgentJournalStatus.Advertised))
                return Reject("AgentUnavailable");
            if (await Pending(db, token)) return Reject("Busy");
            var row = await Lookup(db, request.OperationId, true, token, actor, request.BindingRevision);
            return new(request.RequestId, Item(row), null);
        }
        finally { _submissions.Release(); }
    }
}
