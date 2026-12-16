using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host;

// One database check per published sample. Never cache a recipient across checks.
internal sealed class SnapshotPublisher(Projection projection, Sessions sessions, IDbContextFactory<ControlDb> factory,
    IHubContext<ControlHub> hub, ILogger<SnapshotPublisher> log, AccessPolicy policy, AgentFleet? fleet = null) : BackgroundService
{
    private readonly SnapshotDelivery _delivery = new(hub.Clients.Client);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var batch in projection.Feed.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                using var refresh = new ControlTelemetry.Timer("projection");
                await Publish(batch, timeout.Token);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _delivery.Interrupted();
                if (fleet != null) foreach (var node in fleet.Nodes) node.Interrupted();
                ControlTelemetry.RefreshErrors.Add(1);
                log.LogWarning("Snapshot publication interrupted ({Reason}).", ControlTelemetry.Failure(ex));
            }
        }
    }

    private async Task Publish(SnapshotBatch batch, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        // Reconcile an ambiguous commit without overwriting a newer locally committed revision.
        using (new ControlTelemetry.Timer("projection.settings"))
            projection.Committed((await db.Settings.AsNoTracking().SingleAsync(s => s.Id == 1, token)).Value());

        var revision = batch.State.AutoStart.SettingsRevision;
        List<Notification> pending;
        using (new ControlTelemetry.Timer("projection.outbox"))
            pending = await db.Outbox.Where(n => n.Revision <= revision).ToListAsync(token);
        List<Operator> enabled;
        using (new ControlTelemetry.Timer("projection.recipients"))
            enabled = await db.Operators.AsNoTracking().Where(a => a.Enabled)
                .Select(a => new Operator(a.Id, a.Role, a.Stamp)).ToListAsync(token);
        token.ThrowIfCancellationRequested();
        var recipients = sessions.Recipients(enabled.ToHashSet(), out var ended);
        bool delivered;
        using (new ControlTelemetry.Timer("projection.publish"))
        {
            var valid = projection.Setting == batch.State.AutoStart &&
                batch.State.Latest.CapturedAtUtc is { } time && OperationImpact.IsFresh(time, DateTimeOffset.UtcNow);
            if (fleet == null)
                delivered = await _delivery.Send(batch, valid, recipients, ended, pending.Count != 0, token);
            else
            {
                // A disconnected or unbound connection cannot fall back to the full projection.
                var groups = recipients.ToLookup(sessions.Target);
                var sends = fleet.Nodes.Select(n => n.Publish(batch, hub.Clients.Client, valid,
                    groups[n.Choice.Target].ToArray(), pending.Count != 0, token, sessions, policy));
                var results = await Task.WhenAll(sends.Append(_delivery.Send(batch, valid, [], ended, false, token)));
                delivered = results.All(ok => ok);
            }
        }
        if (!delivered || pending.Count == 0) return;
        using var outbox = new ControlTelemetry.Timer("projection.ack");
        db.Outbox.RemoveRange(pending);
        await db.SaveChangesAsync(token);
    }
}

// One in-flight batch per connection. Never queue data for later delivery to a possibly revoked user.
// A timed-out connection alone needs a reset. Healthy clients continue to receive ordered updates.
internal sealed class SnapshotDelivery(Func<string, IClientProxy> client)
{
    private readonly HashSet<string> _missed = [];
    private Cursor? _last;
    private long _interruptions;
    private bool _reset;
    private long? _announcedRevision;

    internal void Interrupted() => _reset = true;

    internal async Task<bool> Send(SnapshotBatch batch, bool valid, string[] recipients,
        List<(string Connection, Guid Session)> ended, bool pending, CancellationToken token)
    {
        var epoch = batch.State.Cursor.ServerEpoch;
        var gap = _last == null ? batch.Base.Sequence != 0 : _last != batch.Base;
        string? reason = _reset || _interruptions != batch.Interruptions ? "RefreshInterrupted" :
            gap ? "SequenceGap" : batch.TopologyChanged ? "TopologyChanged" :
            pending && batch.AutoStart == null && _announcedRevision != batch.State.AutoStart.SettingsRevision
                ? "PendingCommit" : null;

        async Task<string?> Deliver(string connection, Guid? revoked)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(750));
            var ct = timeout.Token;
            async Task Emit(string name, object value)
            {
                ct.ThrowIfCancellationRequested();
                await client(connection).SendCoreAsync(name, [value], ct);
            }
            try
            {
                if (revoked is Guid session)
                    await Emit(nameof(IAdminEventsV2.SessionEnded), new EndNotice(session, "AccessRevoked"));
                else if (valid)
                {
                    if (reason != null || _missed.Contains(connection))
                        await Emit(nameof(IAdminEventsV2.SnapshotRequired), new ResetNotice(epoch, reason ?? "RefreshInterrupted"));
                    else
                    {
                        foreach (var change in batch.Changes)
                            await Emit(nameof(IAdminEventsV2.ServiceChanged), change);
                        if (batch.AutoStart != null) await Emit(nameof(IAdminEventsV2.AutoStartChanged), batch.AutoStart);
                    }
                    await Emit(nameof(IAdminEventsV2.TelemetryReceived), batch.State.Latest);
                }
                return null;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                ControlTelemetry.DeliveryErrors.Add(1);
                ControlTelemetry.Failure(ex, timedOut: timeout.IsCancellationRequested);
                return revoked == null ? connection : null;
            }
        }

        var failed = await Task.WhenAll(ended.Select(e => Deliver(e.Connection, e.Session))
            .Concat(recipients.Select(connection => Deliver(connection, null))));
        token.ThrowIfCancellationRequested();
        if (!valid)
        {
            Interrupted();
            return false;
        }
        _missed.Clear();
        foreach (var id in failed.OfType<string>()) _missed.Add(id);
        _last = batch.State.Cursor;
        _interruptions = batch.Interruptions;
        _reset = false;
        _announcedRevision = batch.State.AutoStart.SettingsRevision;
        return _missed.Count == 0;
    }
}
