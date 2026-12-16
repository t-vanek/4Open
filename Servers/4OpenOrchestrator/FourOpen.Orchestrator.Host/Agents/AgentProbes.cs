using FourOpen.Agent.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host;

// One diagnostic consumer per supervised environment. A lost acknowledgement only permits ReadStep.
public sealed partial class AgentProbes(AgentOptions options, AgentSessions sessions, TimeProvider clock)
{
    internal async Task<AgentProbe> Lookup(ControlDb db, Guid id, bool enqueue, CancellationToken token, Guid? actor = null, long? expectedRevision = null)
    {
        if (id == Guid.Empty) throw new ArgumentException("Expected a non-empty operation id.");
        var previous = await db.AgentProbes.FindAsync([id], token);
        if (previous != null)
        {
            if (previous.EnvironmentId != options.EnvironmentId || previous.NodeId != options.NodeId)
                throw new InvalidOperationException("Operation belongs to another node.");
            return previous;
        }
        if (!enqueue) throw new InvalidOperationException("Unknown probe operation.");
        var binding = await Binding(db, token);
        if (binding?.Fingerprint == null || binding.NodeId != options.NodeId ||
            expectedRevision.HasValue && expectedRevision.Value != binding.Revision)
            throw new InvalidOperationException("Approve this agent before requesting a probe.");
        var row = new AgentProbe
        {
            OperationId = id, StepId = Guid.NewGuid(), NodeId = options.NodeId, EnvironmentId = options.EnvironmentId,
            BindingRevision = binding.Revision, StartByUtcMs = clock.GetUtcNow().AddSeconds(30).ToUnixTimeMilliseconds()
        };
        db.AgentProbes.Add(row);
        await Save(db, row, token, actor);
        return row;
    }

    private Task<AgentBinding?> Binding(ControlDb db, CancellationToken token) =>
        db.AgentBindings.AsNoTracking().SingleOrDefaultAsync(b => b.EnvironmentId == options.EnvironmentId &&
            b.ServiceId == options.ServiceId, token);

    private async Task<bool> JournalChanged(ControlDb db, AgentBinding binding, Guid id, CancellationToken token) =>
        binding.PinnedJournalId is Guid pinned && pinned != id ||
        await History(db).AnyAsync(r => r.BindingRevision == binding.Revision && r.JournalId != null &&
            r.JournalId != id, token);

    private async Task Save(ControlDb db, AgentProbe row, CancellationToken token, Guid? actor = null)
    {
        if (row.Status is not (ProbeStatus.Queued or ProbeStatus.Issued))
            row.FinishedUtcMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
        db.Audit.Add(new(actor, "Agent.Probe", row.Status.ToString(), row.StepId, row.OperationId));
        await db.SaveChangesAsync(token);
    }

    internal async Task ProcessNext(ControlDb db, Guid epoch,
        Func<string, string, StepRequest, CancellationToken, Task<StepReply>> invoke, CancellationToken token)
    {
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var row = await db.AgentProbes.Where(r => r.EnvironmentId == options.EnvironmentId && r.NodeId == options.NodeId &&
            (r.Status == ProbeStatus.Queued || r.Status == ProbeStatus.Issued))
            .OrderByDescending(r => r.Status == ProbeStatus.Queued && r.StartByUtcMs <= now)
            .ThenBy(r => r.StartByUtcMs).ThenBy(r => r.OperationId).FirstOrDefaultAsync(token);
        if (row == null) return;
        var binding = await Binding(db, token);
        if (binding?.Fingerprint == null || binding.NodeId != row.NodeId || row.NodeId != options.NodeId ||
            binding.Revision != row.BindingRevision)
        {
            row.Status = ProbeStatus.BindingChanged;
            await Save(db, row, token);
            return;
        }
        bool first = row.Status == ProbeStatus.Queued;
        if (first && row.StartByUtcMs <= now)
        {
            row.Status = ProbeStatus.Expired;
            await Save(db, row, token);
            return;
        }
        var target = sessions.CurrentProbeTarget();
        if (target == null || target.Revision != row.BindingRevision) return;
        // Pin the first journal used under an approval. A lost volume requires a new approval.
        if (row.JournalId != null && row.JournalId != target.JournalId ||
            await JournalChanged(db, binding, target.JournalId, token))
        {
            row.Status = ProbeStatus.JournalChanged;
            await Save(db, row, token);
            return;
        }
        var step = new PatchStep(row.OperationId, row.StepId, row.EnvironmentId, row.NodeId, row.BindingRevision,
            target.JournalId, AgentProtocol.Patch, row.StartByUtcMs);
        if (first)
        {
            row.JournalId = target.JournalId;
            row.Digest = step.Fingerprint();
            row.Status = ProbeStatus.Issued;
            await Save(db, row, token);
        }
        else if (row.JournalId == null || row.Digest != step.Fingerprint())
        {
            row.Status = ProbeStatus.Conflict;
            await Save(db, row, token);
            return;
        }
        if (sessions.CurrentProbeTarget() != target) return;
        var request = new StepRequest(epoch, target.SessionId, step);
        var method = first ? nameof(IPatchObserver.ObservePatch) : nameof(IPatchObserver.ReadStep);
        var reply = await invoke(target.Connection, method, request, token);
        var current = await Binding(db, token);
        if (current?.Revision != row.BindingRevision || current.Fingerprint == null || current.NodeId != row.NodeId ||
            sessions.CurrentProbeTarget() != target) return;
        if (reply == null || reply.Request != request) throw new InvalidDataException("Mismatched probe response.");
        row.Status = reply.Outcome switch
        {
            StepOutcome.Observed when reply.State is ObservedState.Running or ObservedState.Stopped &&
                reply.InstanceIdentity.GetValueOrDefault() != Guid.Empty => ProbeStatus.Observed,
            StepOutcome.Unavailable => ProbeStatus.Unavailable,
            StepOutcome.Expired => ProbeStatus.Expired,
            StepOutcome.Conflict => ProbeStatus.Conflict,
            StepOutcome.Unknown or StepOutcome.Missing => ProbeStatus.Unknown,
            _ => throw new InvalidDataException("Invalid probe result.")
        };
        if (row.Status == ProbeStatus.Observed)
        {
            row.Observation = reply.State.ToString();
            row.InstanceIdentity = reply.InstanceIdentity;
        }
        await Save(db, row, token);
    }

    internal async Task Run(IHubContext<AgentHub> hub, IDbContextFactory<ControlDb> factory, Guid epoch,
        ILogger log, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(AgentProtocol.ReportMs));
        while (await timer.WaitForNextTickAsync(token))
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                await using var db = await factory.CreateDbContextAsync(limit.Token);
                await ProcessNext(db, epoch, (connection, method, request, ct) =>
                    hub.Clients.Client(connection).InvokeAsync<StepReply>(method, request, ct), limit.Token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                log.LogWarning("Agent probe deferred ({Reason}). Check connection and journal.", ex.GetType().Name);
            }
        }
    }
}
