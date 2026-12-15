using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using TControl.Server.Control;
using TControl.Server.Ops;

namespace TControl.Host;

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
    // SQL is the queue. The bounded channel only wakes the reader after a commit.
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(1);

    private bool Authorized(Operator op, ServiceActionPlan plan) =>
        policy.Can(op, AccessPolicy.Operations) && policy.CanService(op, plan.Action) &&
        policy.AllowsServiceGroup(op, plan.ServiceId == 0 ? null : plan.Targets[0].GroupId);

    private ServiceActionPlan? Capture(ControlService worker, ServiceActionQuery request, out string error) =>
        ServicePlans.Capture(worker, processes, projection.ServerEpoch, projection.Setting, request, clock.GetUtcNow(), out error, docker);

    private bool Current(ControlService worker, ServiceActionPlan plan) =>
        ServicePlans.Matches(plan, Capture(worker, new(plan.PlanId, plan.ServiceId, plan.Action, plan.Enabled), out _));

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
            var result = await mailbox.ExecuteAsync(worker =>
            {
                var plan = Capture(worker, q, out var error);
                return (plan, error);
            }, token);
            if (result.plan is not { } plan) return Reject(result.error);
            if (!Authorized(op, plan)) return Reject("Forbidden");
            await using var db = await factory.CreateDbContextAsync(token);
            if (await Busy(db, plan, token)) return Reject("Busy");
            _plans.Add(plan.PlanId, new(op, message.Connection, plan));
            return new(q.RequestId, plan, null);
        }
        finally { _writer.Release(); }
    }

    private static async Task<bool> Busy(ControlDb db, ServiceActionPlan plan, CancellationToken token)
    {
        var outstanding = await (from job in db.Dispatches
            join report in db.ServiceActionReports on new { job.OperatorId, job.OperationId }
                equals new { report.OperatorId, report.OperationId } into reports
            from r in reports.DefaultIfEmpty()
            select r.PlanJson).Take(32).ToListAsync(token);
        return outstanding.Count >= 32 || outstanding.Any(json => json == null ||
            ServicePlans.Conflicts(plan, JsonSerializer.Deserialize<ServiceActionPlan>(json)!));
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
            var plan = pending.Plan;
            if (!Authorized(op, plan)) return Reject("Forbidden");
            if (await Busy(db, plan, token)) return Reject("Busy");
            var setting = await db.Settings.SingleAsync(s => s.Id == 1, token);
            var valid = await mailbox.ExecuteAsync(worker => Current(worker, plan), token);
            var now = clock.GetUtcNow();
            if (now >= plan.ExpiresUtc) return Reject("PlanExpired");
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
                record.StepsJson = JsonSerializer.Serialize(new[] { new ServiceActionStep(0, "AutoStart", true, true) });
            }
            else db.Dispatches.Add(new Dispatch { OperatorId = op.Id, OperationId = q.OperationId, Role = op.Role,
                Stamp = op.Stamp, Action = plan.Action, ServiceId = plan.ServiceId, EnqueuedUtc = now.UtcTicks });
            // One transaction consumes the unique plan, records its guard, receipt, audit and dispatch/outbox.
            long saving = Stopwatch.GetTimestamp();
            await db.SaveChangesAsync(token);
            ControlTelemetry.Phase("sql", saving);
            _plans.Remove(q.PlanId);
            if (receipt.State == OperationStates.Accepted) _wake.Writer.TryWrite(true);
            else projection.Committed(setting.Value());
            return new(q.RequestId, receipt.Result(), null);
        }
        finally { _writer.Release(); }
    }

    public static ServiceActionReport Report(ServiceActionRecord record, Operation result) =>
        new(result, JsonSerializer.Deserialize<ServiceActionPlan>(record.PlanJson)!, record.AcceptedUtc, record.ExecuteByUtc,
            record.StartedUtc, record.StepsJson == null ? [] : JsonSerializer.Deserialize<ServiceActionStep[]>(record.StepsJson)!);

    public static async Task Recover(ControlDb db)
    {
        // Old receipts without a dispatch fence cannot prove whether the action had already begun.
        var interrupted = await db.Receipts.Where(r => r.State == OperationStates.Accepted &&
            !db.Dispatches.Any(d => d.OperatorId == r.OperatorId && d.OperationId == r.OperationId)).ToListAsync();
        foreach (var receipt in interrupted)
        {
            receipt.State = OperationStates.Unknown;
            receipt.Reason = receipt.Command.StartsWith("Announcement/", StringComparison.Ordinal)
                ? "AnnouncementInterrupted" : "UntrackedBeforeRestart";
        }
        await db.SaveChangesAsync();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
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
        await using var db = await factory.CreateDbContextAsync(token);
        var job = await db.Dispatches.OrderBy(d => d.EnqueuedUtc).ThenBy(d => d.OperationId).FirstOrDefaultAsync(token);
        if (job == null) return false;
        var receipt = await db.Receipts.FindAsync([job.OperatorId, job.OperationId], token);
        if (receipt?.State == OperationStates.Accepted)
        {
            var record = await db.ServiceActionReports.FindAsync([job.OperatorId, job.OperationId], token);
            var op = new Operator(job.OperatorId, job.Role, job.Stamp);
            if (job.Started)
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
                var plan = JsonSerializer.Deserialize<ServiceActionPlan>(record.PlanJson)!;
                if (!Authorized(op, plan) || !await accounts.IsCurrent(op, token))
                {
                    receipt.State = OperationStates.Rejected;
                    receipt.Reason = "Forbidden";
                }
                else if (clock.GetUtcNow() >= record.ExecuteByUtc || plan.ServerEpoch != projection.ServerEpoch)
                {
                    receipt.State = OperationStates.Rejected;
                    receipt.Reason = plan.ServerEpoch != projection.ServerEpoch ? "TargetChanged" : "PlanExpired";
                }
                else
                {
                    // A crash beyond this fence is ambiguous. Never replay a possible external effect.
                    job.Started = true;
                    record.StartedUtc = clock.GetUtcNow();
                    ControlTelemetry.QueueWait.Record((record.StartedUtc.Value - record.AcceptedUtc).TotalMilliseconds);
                    db.Audit.Add(new(job.OperatorId, receipt.Command, "Dispatching", operationId: job.OperationId));
                    await db.SaveChangesAsync(token);
                    await Dispatch(plan, record, receipt, op, token);
                }
            }
        }
        db.Dispatches.Remove(job);
        await db.SaveChangesAsync(token);
        return true;
    }

    private async Task Dispatch(ServiceActionPlan plan, ServiceActionRecord record, Receipt receipt, Operator op,
        CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ServicePlans.ExecutionTimeout(plan));
        try
        {
            var work = await mailbox.ExecuteAsync(worker =>
            {
                if (!Authorized(op, plan)) return ("Forbidden", (Task<ServiceActionStep[]>?)null);
                if (!Current(worker, plan)) return ("TargetChanged", null);
                if (clock.GetUtcNow() >= record.ExecuteByUtc) return ("PlanExpired", null);
                return ((string?)null, ServicePlans.Begin(worker, plan, docker, timeout.Token));
            }, timeout.Token);
            if (work.Item2 == null)
            {
                receipt.State = OperationStates.Rejected;
                receipt.Reason = work.Item1;
                return;
            }
            var steps = await work.Item2.WaitAsync(timeout.Token);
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
            log.LogWarning("Unconfirmed operation {Operation} ({Error})", receipt.OperationId, ex.GetType().Name);
            receipt.State = OperationStates.Unknown;
            receipt.Reason = "Unconfirmed";
        }
    }
}
