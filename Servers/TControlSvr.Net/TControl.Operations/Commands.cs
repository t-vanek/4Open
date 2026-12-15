using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using TControl.Server.Control;
using TControl.Server.Ops;

namespace TControl.Host;

public sealed record SetAutoStart(string Connection, SetAutoStartCommand Request);
public sealed record ManageService(string Connection, ServiceCommand Request);

public static class CommandHandler
{
    public static Task<Reply<Operation>> Handle(SetAutoStart message, Commands commands, CancellationToken token)
        => commands.Apply(message.Connection, message.Request, null, token);
    public static Task<Reply<Operation>> Handle(ManageService message, Commands commands, CancellationToken token)
        => commands.Apply(message.Connection, null, message.Request, token);
}

public interface ISettingsSink { void Committed(AutoStartSetting setting); }

public sealed class Commands(Sessions sessions, Accounts accounts, AccessPolicy policy, ISettingsSink projection,
    IDbContextFactory<ControlDb> factory, ControlMailbox mailbox, IServiceController processes, ILogger<Commands> log) : BackgroundService
{
    private readonly SemaphoreSlim _writer = new(1, 1);
    // SQL is the queue. The bounded channel only wakes the reader after a commit.
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(1);

    internal async Task<Reply<Operation>> Apply(string connection, SetAutoStartCommand? setting,
        ServiceCommand? service, CancellationToken token)
    {
        Guid requestId = setting?.RequestId ?? service!.RequestId;
        Guid id = setting?.OperationId ?? service!.OperationId;
        Reply<Operation> Reject(string code) => new(requestId, null, new(code));
        if (requestId == Guid.Empty || id == Guid.Empty ||
            setting is { Enabled: null } or { ExpectedSettingsRevision: < 0 } ||
            service is { ServiceId: 0 } or { Action: not ("Start" or "Stop" or "Reconnect") })
            return Reject("InvalidRequest");
        var command = setting != null ? $"AutoStart/{setting.ExpectedSettingsRevision}/{setting.Enabled}"
            : $"{service!.Action}/{service.ServiceId}";
        if (!await _writer.WaitAsync(TimeSpan.FromSeconds(2), token)) return Reject("Busy");
        try
        {
            var permission = setting != null ? AccessPolicy.AutoStart : AccessPolicy.ForService(service!.Action);
            if (sessions.Authorize(connection) is not { } op || !policy.Can(op, permission) || !await accounts.IsCurrent(op, token))
                return Reject("Forbidden");
            await using var db = await factory.CreateDbContextAsync(token);
            var prior = await db.Receipts.FindAsync([op.Id, id], token);
            if (prior != null) return prior.Command == command ? new(requestId, prior.Result(), null) : Reject("OperationConflict");
            var receipt = new Receipt { OperatorId = op.Id, OperationId = id, Command = command, State = OperationStates.Accepted };
            db.Receipts.Add(receipt);
            if (setting != null)
            {
                var current = await db.Settings.SingleAsync(s => s.Id == 1, token);
                if (current.Revision != setting.ExpectedSettingsRevision)
                {
                    receipt.State = OperationStates.Rejected;
                    receipt.Reason = "VersionConflict";
                }
                else
                {
                    current.Enabled = setting.Enabled!.Value;
                    current.Revision++;
                    db.Outbox.Add(new Notification { Enabled = current.Enabled, Revision = current.Revision });
                    receipt.State = OperationStates.Applied;
                }
                receipt.Enabled = current.Enabled;
                receipt.Revision = current.Revision;
                // EF wraps the version check, audit and outbox write in a single transaction.
                await db.SaveChangesAsync(token);
                projection.Committed(current.Value());
            }
            else
            {
                if (await db.Dispatches.CountAsync(token) >= 32) return Reject("Busy");
                db.Dispatches.Add(new Dispatch
                {
                    OperatorId = op.Id, OperationId = id, Role = op.Role, Stamp = op.Stamp,
                    Action = service!.Action, ServiceId = service.ServiceId
                });
                await db.SaveChangesAsync(token);
                _wake.Writer.TryWrite(true);
            }
            return new(requestId, receipt.Result(), null);
        }
        finally { _writer.Release(); }
    }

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
        if (receipt?.State != OperationStates.Accepted)
        {
            db.Dispatches.Remove(job);
            await db.SaveChangesAsync(token);
            return true;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        uint target = checked((uint)job.ServiceId);
        // Wait for topology loading before claiming a job.
        var observed = await mailbox.ExecuteAsync(s =>
        {
            var service = s.State.FindService(target);
            if (service == null) return "Absent";
            if (!job.Started) return "Ready";
            var status = processes.GetStatus(service) ?? service.Status;
            return $"Status/{status}/Restart/{service.ManagerControl}";
        }, timeout.Token);
        var op = new Operator(job.OperatorId, job.Role, job.Stamp);
        if (job.Started)
        {
            // A live process or connection does not prove which command caused it.
            receipt.State = OperationStates.Unknown;
            receipt.Reason = "CheckService/" + observed;
            ControlTelemetry.Recovery.Add(1);
        }
        else if (!policy.Can(op, AccessPolicy.ForService(job.Action)) || !await accounts.IsCurrent(op, token))
        {
            receipt.State = OperationStates.Rejected;
            receipt.Reason = "Forbidden";
        }
        else
        {
            // Once this commits no later worker may retry the external effect.
            job.Started = true;
            db.Audit.Add(new(job.OperatorId, receipt.Command, "Dispatching", operationId: job.OperationId));
            await db.SaveChangesAsync(token);
            try
            {
                var work = await mailbox.ExecuteAsync(s => job.Action == "Reconnect"
                    ? Task.FromResult(s.Reconnect(target)) : s.ManageProcessAsync(target, job.Action == "Start"), timeout.Token);
                bool success = await work.WaitAsync(timeout.Token);
                receipt.State = success ? OperationStates.Applied : OperationStates.Failed;
                if (!success) receipt.Reason = "ServiceUnavailableOrUnchanged";
            }
            catch (Exception)
            {
                receipt.State = OperationStates.Unknown;
                receipt.Reason = "Unconfirmed";
            }
        }
        db.Dispatches.Remove(job);
        await db.SaveChangesAsync(token);
        return true;
    }
}
