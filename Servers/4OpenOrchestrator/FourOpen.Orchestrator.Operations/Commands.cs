using FourOpen.Orchestrator.Planning;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using FourOpen.Orchestrator.Core.Control;
using FourOpen.Orchestrator.Core.Ops;

namespace FourOpen.Orchestrator.Host;

public sealed record PlanService(string Connection, ServiceActionQuery Request, long Sent);
public sealed record SubmitService(string Connection, ConfirmServiceAction Request, long Sent);

public static class CommandHandler
{
    public static Task<Reply<ServiceActionPlan>> Handle(PlanService message, Commands commands, CancellationToken token)
        => commands.Preview(message, token);
    public static Task<Reply<Operation>> Handle(SubmitService message, Commands commands, CancellationToken token)
        => commands.Apply(message, token);
}

public interface ISettingsSink
{
    Guid ServerEpoch { get; }
    AutoStartSetting? Setting { get; }
    void Committed(AutoStartSetting setting);
}

public sealed class Commands(Sessions sessions, Accounts accounts, AccessPolicy policy, ISettingsSink projection,
    IDbContextFactory<ControlDb> factory, ControlMailbox mailbox, IServiceController processes, ILogger<Commands> log,
    TimeProvider clock, DockerControl? docker = null) : BackgroundService
{
    private sealed record Pending(Operator Owner, string Connection, ServiceActionPlan Plan);
    private readonly Dictionary<Guid, Pending> _plans = [];
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly SemaphoreSlim _executor = new(1, 1);
    private volatile bool _refreshGate;
    // SQL is the queue. The bounded channel only wakes the reader after a commit.
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(1);

    private readonly ServicePlanReader _reader = new(processes, docker);

    internal static bool Authorized(AccessPolicy policy, Operator op, ServiceActionPlan plan)
    {
        if (!policy.Can(op, AccessPolicy.Operations) || !policy.CanService(op, plan.Action)) return false;
        if (plan.ServiceId == 0) return plan.Action == "AutoStart" && policy.AllowsServiceGroup(op, null);
        if (plan.Action == "AutoStart" || plan.Targets is not { Length: > 0 }) return false;
        var group = plan.Targets[0].GroupId;
        return policy.AllowsServiceGroup(op, group) && plan.Targets.All(t => t.GroupId == group)
            && plan.Targets.Any(t => t.ServiceId == plan.ServiceId);
    }

    private PlanCapture Read(ControlService worker, ServiceActionQuery request) =>
        _reader.Read(worker, projection.ServerEpoch, projection.Setting, request, clock.GetUtcNow());

    private bool Current(ControlService worker, ServiceActionPlan plan)
    {
        var captured = Read(worker, new(plan.PlanId, plan.ServiceId, plan.Action, plan.Enabled));
        return PlanGuard.Matches(plan, captured.Decide(plan.PlanId).Plan);
    }

    private async Task<bool> Enter(long sent, CancellationToken token)
    {
        ControlTelemetry.Phase("handler", sent);
        long waiting = Stopwatch.GetTimestamp();
        bool entered = await _writer.WaitAsync(TimeSpan.FromSeconds(2), token);
        ControlTelemetry.Phase("writer", waiting);
        return entered;
    }

    internal async Task<Reply<ServiceActionPlan>> Preview(PlanService message, CancellationToken token)
    {
        var q = message.Request;
        Reply<ServiceActionPlan> Reject(string code) => new(q.RequestId, null, new(code));
        if (!AccessPolicy.IsServiceAction(q.Action) || (q.Action == "AutoStart") != (q.ServiceId == 0) ||
            (q.Action is "AutoStart" or "RestartPolicy") != q.Enabled.HasValue) return Reject("InvalidRequest");
        if (!await Enter(message.Sent, token)) return Reject("Busy");
        try
        {
            if (sessions.Authorize(message.Connection) is not { } op || !policy.Can(op, AccessPolicy.Operations) ||
                !policy.CanService(op, q.Action)) return Reject("Forbidden");
            foreach (var key in _plans.Where(p => p.Value.Plan.ExpiresUtc <= clock.GetUtcNow()).Select(p => p.Key).ToArray())
                _plans.Remove(key);
            if (_plans.Count >= 512 || _plans.Values.Count(p => p.Owner.Id == op.Id) >= 16) return Reject("Busy");
            var captured = await mailbox.ExecuteAsync(worker => Read(worker, q), token);
            // The preview uses detached values. Confirmation and dispatch re-read the live targets.
            var result = captured.Decide(Guid.NewGuid());
            if (result.Plan is not { } plan) return Reject(result.Error);
            if (!Authorized(policy, op, plan)) return Reject("Forbidden");
            await using var db = await factory.CreateDbContextAsync(token);
            var held = await db.ServiceReservations.AsNoTracking().ToListAsync(token);
            if (await Conflict(db, plan, held, token) is { } conflict) return Reject(conflict);
            _plans.Add(plan.PlanId, new(op, message.Connection, plan));
            return new(q.RequestId, plan, null);
        }
        finally { _writer.Release(); }
    }

    internal static async Task<string?> Conflict(ControlDb db, ServiceActionPlan plan,
        List<ServiceReservation> held, CancellationToken token)
    {
        if (ServiceReservations.Conflicts(plan, held))
        {
            var uncertain = await (from r in db.ServiceReservations.AsNoTracking()
                join receipt in db.Receipts on new { r.OperatorId, r.OperationId }
                    equals new { receipt.OperatorId, receipt.OperationId }
                where receipt.State == OperationStates.Unknown
                select r).ToListAsync(token);
            return ServiceReservations.Conflicts(plan, uncertain) ? "ReviewRequired" : "Busy";
        }
        return await db.Dispatches.CountAsync(token) >= 32 ? "Busy" : null;
    }

    internal async Task<Reply<Operation>> Apply(SubmitService message, CancellationToken token)
    {
        var q = message.Request;
        Reply<Operation> Reject(string code) => new(q.RequestId, null, new(code));
        if (q.OperationId == Guid.Empty || q.PlanId == Guid.Empty) return Reject("InvalidRequest");
        if (!await Enter(message.Sent, token)) return Reject("Busy");
        try
        {
            if (sessions.Authorize(message.Connection) is not { } op || !policy.Can(op, AccessPolicy.Operations) ||
                !await accounts.IsCurrent(op, token)) return Reject("Forbidden");
            await using var db = await factory.CreateDbContextAsync(token);
            var prior = await db.Receipts.FindAsync([op.Id, q.OperationId], token);
            if (prior != null)
            {
                var previous = await db.ServiceActionReports.FindAsync([op.Id, q.OperationId], token);
                return previous?.PlanId == q.PlanId ? new(q.RequestId, prior.Result(), null) : Reject("OperationConflict");
            }
            if (await db.ServiceActionReports.AnyAsync(r => r.OperatorId == op.Id && r.PlanId == q.PlanId, token))
                return Reject("PlanConsumed");
            if (!_plans.TryGetValue(q.PlanId, out var pending) || pending.Connection != message.Connection || pending.Owner != op)
                return Reject("PlanExpired");
            var plan = ServiceSteps.Assign(pending.Plan);
            if (!Authorized(policy, op, plan)) return Reject("Forbidden");
            var held = await db.ServiceReservations.AsNoTracking().ToListAsync(token);
            if (await Conflict(db, plan, held, token) is { } conflict) return Reject(conflict);
            var setting = await db.Settings.SingleAsync(s => s.Id == 1, token);
            projection.Committed(setting.Value());
            var claims = ServiceReservations.For(op.Id, q.OperationId, plan);
            _refreshGate = true;
            ServiceReservations.Publish(mailbox.Reservations, [.. held, .. claims], plan.ServiceId == 0);
            var valid = await mailbox.ExecuteAsync(worker => Current(worker, plan), token);
            var now = clock.GetUtcNow();
            if (now >= plan.ExpiresUtc)
            {
                ServiceReservations.Publish(mailbox.Reservations, held);
                _refreshGate = false;
                return Reject("PlanExpired");
            }
            var receipt = new Receipt { OperatorId = op.Id, OperationId = q.OperationId,
                Command = $"{plan.Action}/{plan.ServiceId}/{plan.Enabled}", State = OperationStates.Accepted };
            var record = new ServiceActionRecord { OperatorId = op.Id, OperationId = q.OperationId, PlanId = plan.PlanId,
                PlanJson = JsonSerializer.Serialize(plan), AcceptedUtc = now, ExecuteByUtc = now.AddSeconds(30) };
            db.Receipts.Add(receipt);
            db.ServiceActionReports.Add(record);
            db.ServiceHistoryIndex.AddRange(HistoryEntry.From(record, plan));
            if (setting.Value() != plan.AutoStart || !valid)
            {
                receipt.State = OperationStates.Rejected;
                receipt.Reason = setting.Value() != plan.AutoStart ? "VersionConflict" : "TargetChanged";
                receipt.Enabled = setting.Enabled;
                receipt.Revision = setting.Revision;
            }
            else if (plan.Action == "AutoStart")
            {
                setting.Enabled = plan.Enabled!.Value;
                setting.Revision++;
                db.Outbox.Add(new Notification { Enabled = setting.Enabled, Revision = setting.Revision });
                receipt.State = OperationStates.Applied;
                receipt.Enabled = setting.Enabled;
                receipt.Revision = setting.Revision;
                record.StartedUtc = now;
                record.StepsJson = JsonSerializer.Serialize(ServiceSteps.Identify(plan, [new(0, "AutoStart", true, true)]));
            }
            else
            {
                db.ServiceReservations.AddRange(claims);
                db.Dispatches.Add(new Dispatch { OperatorId = op.Id, OperationId = q.OperationId, Role = op.Role,
                    Stamp = op.Stamp, Action = plan.Action, ServiceId = plan.ServiceId, EnqueuedUtc = now.UtcTicks });
            }
            // One transaction consumes the unique plan, records its guard, receipt, audit and dispatch/outbox.
            using (new ControlTelemetry.Timer("sql")) await db.SaveChangesAsync(token);
            _plans.Remove(q.PlanId);
            if (receipt.State == OperationStates.Accepted) _wake.Writer.TryWrite(true);
            else
            {
                projection.Committed(setting.Value());
                ServiceReservations.Publish(mailbox.Reservations, held);
            }
            _refreshGate = false;
            return new(q.RequestId, receipt.Result(), null);
        }
        finally { _writer.Release(); }
    }

    public static ServiceActionReport Report(ServiceActionRecord record, Operation result) =>
        new(result, JsonSerializer.Deserialize<ServiceActionPlan>(record.PlanJson)!, record.AcceptedUtc, record.ExecuteByUtc,
            record.StartedUtc, record.StepsJson == null ? [] : JsonSerializer.Deserialize<ServiceActionStep[]>(record.StepsJson)!);

    public static async Task Recover(ControlDb db, ControlMailbox mailbox)
    {
        // Old receipts without a dispatch fence cannot prove whether the action had already begun.
        var interrupted = await db.Receipts.Where(r => r.State == OperationStates.Accepted &&
            !db.Dispatches.Any(d => d.OperatorId == r.OperatorId && d.OperationId == r.OperationId)).ToListAsync();
        var held = await db.ServiceReservations.ToListAsync();
        void Retain(Guid actor, Guid operation)
        {
            if (held.Any(r => r.OperatorId == actor && r.OperationId == operation)) return;
            // A pre-upgrade or damaged dispatch cannot prove its full footprint.
            var hold = new ServiceReservation { OperatorId = actor, OperationId = operation,
                ResourceId = ServiceReservation.EnvironmentHold };
            db.ServiceReservations.Add(hold);
            held.Add(hold);
        }
        foreach (var receipt in interrupted)
        {
            receipt.State = OperationStates.Unknown;
            receipt.Reason = receipt.Command.StartsWith("Announcement/", StringComparison.Ordinal)
                ? "AnnouncementInterrupted" : "UntrackedBeforeRestart";
            if (receipt.Reason == "UntrackedBeforeRestart") Retain(receipt.OperatorId, receipt.OperationId);
        }
        foreach (var job in await db.Dispatches.Where(j => j.Started ||
            db.ServiceActionReports.Any(r => r.OperatorId == j.OperatorId && r.OperationId == j.OperationId &&
                r.StartedUtc != null)).ToListAsync())
        {
            var receipt = await db.Receipts.FindAsync(job.OperatorId, job.OperationId)
                ?? throw new InvalidOperationException("Started dispatch without receipt. Inspect control state.");
            if (receipt.State == OperationStates.Accepted)
            {
                receipt.State = OperationStates.Unknown;
                receipt.Reason = "CheckService";
                ControlTelemetry.Recovery.Add(1);
            }
            if (receipt.State == OperationStates.Unknown) Retain(job.OperatorId, job.OperationId);
            db.Dispatches.Remove(job);
        }
        await db.SaveChangesAsync();
        ServiceReservations.Publish(mailbox.Reservations, held);
    }

    // A canceled SQL save can have committed. Keep the temporary gate until a fresh read proves otherwise.
    private async Task RefreshGate(CancellationToken token)
    {
        await _writer.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var setting = await db.Settings.SingleAsync(s => s.Id == 1, token);
            var held = await db.ServiceReservations.AsNoTracking().ToListAsync(token);
            projection.Committed(setting.Value());
            ServiceReservations.Publish(mailbox.Reservations, held);
            _refreshGate = false;
        }
        finally { _writer.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_refreshGate) await RefreshGate(stoppingToken);
                if (await ProcessNext(stoppingToken)) continue;
                using var wake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                wake.CancelAfter(TimeSpan.FromSeconds(3));
                try { await _wake.Reader.ReadAsync(wake.Token); }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.LogWarning("Pending operation deferred ({Error}).", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }

    internal async Task<bool> ProcessNext(CancellationToken token)
    {
        await _executor.WaitAsync(token);
        try { return await ProcessOne(token); }
        finally { _executor.Release(); }
    }

    private async Task<bool> ProcessOne(CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var job = await db.Dispatches.OrderBy(d => d.EnqueuedUtc).ThenBy(d => d.OperationId)
            .ThenBy(d => d.OperatorId).FirstOrDefaultAsync(token);
        if (job == null) return false;
        using var span = ControlTelemetry.Source.StartActivity("control.dispatch");
        span?.SetTag("control.operation_id", job.OperationId.ToString());
        var receipt = await db.Receipts.FindAsync([job.OperatorId, job.OperationId], token);
        var claims = await db.ServiceReservations.Where(r => r.OperatorId == job.OperatorId &&
            r.OperationId == job.OperationId).ToListAsync(token);
        if (receipt?.State == OperationStates.Accepted)
        {
            var record = await db.ServiceActionReports.FindAsync([job.OperatorId, job.OperationId], token);
            var op = new Operator(job.OperatorId, job.Role, job.Stamp);
            if (job.Started || record?.StartedUtc != null)
            {
                receipt.State = OperationStates.Unknown;
                receipt.Reason = "CheckService";
                ControlTelemetry.Recovery.Add(1);
            }
            else if (record == null)
            {
                receipt.State = OperationStates.Rejected;
                receipt.Reason = "PreviewRequired";
            }
            else
            {
                var plan = ServiceReservations.Read(job, record);
                if (plan == null)
                {
                    receipt.State = OperationStates.Rejected;
                    receipt.Reason = "InvalidPlan";
                }
                else if (!Authorized(policy, op, plan) || !await accounts.IsCurrent(op, token))
                {
                    receipt.State = OperationStates.Rejected;
                    receipt.Reason = "Forbidden";
                }
                else if (clock.GetUtcNow() >= record.ExecuteByUtc || plan.ServerEpoch != projection.ServerEpoch)
                {
                    receipt.State = OperationStates.Rejected;
                    receipt.Reason = plan.ServerEpoch != projection.ServerEpoch ? "TargetChanged" : "PlanExpired";
                }
                else if (!ServiceReservations.Owns(job, plan, claims) || !ServiceSteps.Valid(plan))
                {
                    receipt.State = OperationStates.Rejected;
                    receipt.Reason = "ReservationMismatch";
                }
                else
                {
                    // A crash beyond this fence is ambiguous. Never replay a possible external effect.
                    job.Started = true;
                    record.StartedUtc = clock.GetUtcNow();
                    ControlTelemetry.QueueWait.Record((record.StartedUtc.Value - record.AcceptedUtc).TotalMilliseconds);
                    db.Audit.Add(new(job.OperatorId, receipt.Command, "Dispatching", operationId: job.OperationId));
                    await db.SaveChangesAsync(token);
                    using (new ControlTelemetry.Timer("dispatch")) await Dispatch(plan, record, receipt, op, token);
                }
            }
        }
        await _writer.WaitAsync(token);
        try
        {
            db.Dispatches.Remove(job);
            if (receipt != null && receipt.State != OperationStates.Unknown) db.ServiceReservations.RemoveRange(claims);
            _refreshGate = true;
            await db.SaveChangesAsync(token);
            ServiceReservations.Publish(mailbox.Reservations, await db.ServiceReservations.AsNoTracking().ToListAsync(token));
            _refreshGate = false;
            return true;
        }
        finally { _writer.Release(); }
    }

    private async Task Dispatch(ServiceActionPlan plan, ServiceActionRecord record, Receipt receipt, Operator op,
        CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ServiceExecution.ExecutionTimeout(plan));
        try
        {
            var work = await mailbox.ExecuteAsync(worker =>
            {
                if (!Authorized(policy, op, plan)) return ("Forbidden", (Task<ServiceActionStep[]>?)null);
                if (!Current(worker, plan)) return ("TargetChanged", null);
                if (clock.GetUtcNow() >= record.ExecuteByUtc) return ("PlanExpired", null);
                return ((string?)null, ServiceExecution.Begin(worker, plan, docker, timeout.Token));
            }, timeout.Token);
            if (work.Item2 == null)
            {
                receipt.State = OperationStates.Rejected;
                receipt.Reason = work.Item1;
                return;
            }
            var steps = ServiceSteps.Identify(plan, await work.Item2.WaitAsync(timeout.Token));
            record.StepsJson = JsonSerializer.Serialize(steps);
            receipt.State = !steps[0].Success ? OperationStates.Failed :
                steps.Any(s => s.Persisted == false) ? OperationStates.Partial : OperationStates.Applied;
            receipt.Reason = receipt.State switch
            {
                OperationStates.Partial => "RestartNotPersisted",
                OperationStates.Failed => "ServiceUnavailableOrUnchanged",
                _ => null
            };
        }
        catch (Exception ex)
        {
            ControlTelemetry.Failure(ex, timedOut: timeout.IsCancellationRequested && !token.IsCancellationRequested);
            log.LogWarning("Unconfirmed operation {Operation} ({Error})", receipt.OperationId, ex.GetType().Name);
            receipt.State = OperationStates.Unknown;
            receipt.Reason = "Unconfirmed";
        }
    }
}
