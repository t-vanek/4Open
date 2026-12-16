using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host;

public sealed class HistoryReader(IDbContextFactory<ControlDb> factory, IDataProtectionProvider protection,
    Projection projection)
{
    private sealed record Position(long Ticks, Guid Id);

    // Keep the database's native GUID ordering for both ORDER BY and the seek predicate.
    private ITimeLimitedDataProtector Cursor<T>(Guid actor, T filters) =>
        protection.CreateProtector("4Open.History.v1", typeof(T).Name, projection.ServerEpoch.ToString(),
            actor.ToString(), Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(filters))))
            .ToTimeLimitedDataProtector();

    private static bool Read(ITimeLimitedDataProtector protector, string? value, out Position? position)
    {
        position = null;
        if (value == null) return true;
        if (value.Length is 0 or > 1024) return false;
        try
        {
            position = JsonSerializer.Deserialize<Position>(protector.Unprotect(value, out _));
            return position != null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException) { return false; }
    }

    private static string Next(ITimeLimitedDataProtector protector, long ticks, Guid id) =>
        protector.Protect(JsonSerializer.Serialize(new Position(ticks, id)), TimeSpan.FromMinutes(15));

    private static bool Valid(DateTimeOffset from, DateTimeOffset until, int limit) =>
        limit is >= 1 and <= 100 && from.Offset == TimeSpan.Zero && until.Offset == TimeSpan.Zero &&
        from < until && until - from <= TimeSpan.FromDays(31);

    public async Task<Reply<ServiceHistoryPage>> List(Guid actor, ServiceHistoryQuery q, CancellationToken token,
        AgentTarget? instance = null, byte[]? groups = null)
    {
        if (!Valid(q.FromUtc, q.UntilUtc, q.Limit) ||
            q.Action != null && !AccessPolicy.IsServiceAction(q.Action) &&
                !(instance != null && q.Action is "Recovery" or "Maintenance" or "AutoRecovery") ||
            q.States is { Length: 0 or > 6 } || q.States?.Any(s => s is not
                ("Accepted" or "Applied" or "Rejected" or "Partial" or "Failed" or "Unknown")) == true)
            return new(q.RequestId, null, new("InvalidRequest"));
        var filters = q with { RequestId = default, Continuation = null };
        if (instance != null) return await ListAgent(actor, instance, groups, q, Cursor(actor, new { instance, groups, filters }), token);
        var cursor = Cursor(actor, filters);
        if (!Read(cursor, q.Continuation, out var end)) return new(q.RequestId, null, new("InvalidCursor"));

        await using var db = await factory.CreateDbContextAsync(token);
        var rows = db.ServiceHistoryIndex.AsNoTracking().Where(h => h.OperatorId == actor &&
            h.AcceptedTicks >= q.FromUtc.UtcTicks && h.AcceptedTicks < q.UntilUtc.UtcTicks);
        rows = q.ServiceId is uint service ? rows.Where(h => h.ServiceId == service) : rows.Where(h => h.IsPrimary);
        if (q.Action != null) rows = rows.Where(h => h.Action == q.Action);
        if (end != null) rows = rows.Where(h => h.AcceptedTicks < end.Ticks ||
            h.AcceptedTicks == end.Ticks && h.OperationId.CompareTo(end.Id) < 0);
        var receipts = db.Receipts.AsNoTracking();
        if (q.States != null) receipts = receipts.Where(r => q.States.Contains(r.State));
        var page = await (from h in rows
            join r in receipts on new { h.OperatorId, h.OperationId } equals new { r.OperatorId, r.OperationId }
            orderby h.AcceptedTicks descending, h.OperationId descending
            select new { h, r.State, r.Reason }).Take(q.Limit + 1).ToArrayAsync(token);
        var items = page.Take(q.Limit).Select(x => new ServiceHistoryItem(x.h.OperationId,
            new(x.h.AcceptedTicks, TimeSpan.Zero), x.h.Action, (uint)x.h.TargetId, x.h.TargetName,
            (uint)x.h.ServiceId, x.h.ServiceName, x.State, x.Reason)).ToArray();
        return new(q.RequestId, new(items, page.Length > q.Limit
            ? Next(cursor, items[^1].AcceptedUtc.UtcTicks, items[^1].OperationId) : null), null);
    }

    private async Task<Reply<ServiceHistoryPage>> ListAgent(Guid actor, AgentTarget instance, byte[]? groups,
        ServiceHistoryQuery q, ITimeLimitedDataProtector cursor, CancellationToken token)
    {
        if (!Read(cursor, q.Continuation, out var end)) return new(q.RequestId, null, new("InvalidCursor"));
        await using var db = await factory.CreateDbContextAsync(token);
        // Receipts use millisecond precision. Round both exclusive end and inclusive start upwards.
        static long Ceiling(DateTimeOffset t) => t.ToUnixTimeMilliseconds() + (t.Ticks % TimeSpan.TicksPerMillisecond == 0 ? 0 : 1);
        var from = Ceiling(q.FromUtc);
        var until = Ceiling(q.UntilUtc);
        var rows = db.AgentOperations.AsNoTracking().Where(r => r.OperatorId == actor &&
            r.NodeId == instance.NodeId && r.EnvironmentId == instance.EnvironmentId && r.PatchId == instance.ServiceId &&
            r.AcceptedMs >= from && r.AcceptedMs < until);
        if (groups != null) rows = rows.Where(r => groups.Contains(r.GroupId));
        if (q.ServiceId is uint service) rows = rows.Where(r => r.Targets.Any(t => t.ServiceId == service));
        if (q.Action != null) rows = rows.Where(r => r.Action == q.Action);
        if (q.States != null)
        {
            if (q.IncludeReadinessIssues)
                rows = rows.Where(r => q.States.Contains(r.State) || db.AgentVerifications.Any(v =>
                    v.NodeId == r.NodeId && v.OperationId == r.OperationId &&
                    (v.Readiness == ServiceReadiness.Degraded || v.Readiness == ServiceReadiness.Unverified ||
                     v.Readiness == ServiceReadiness.Failed)));
            else rows = rows.Where(r => q.States.Contains(r.State));
        }
        if (end != null) rows = rows.Where(r => r.AcceptedMs < end.Ticks ||
            r.AcceptedMs == end.Ticks && r.OperationId.CompareTo(end.Id) < 0);
        var page = await rows.OrderByDescending(r => r.AcceptedMs).ThenByDescending(r => r.OperationId)
            .Take(q.Limit + 1).ToArrayAsync(token);
        var ids = page.Take(q.Limit).Select(r => r.OperationId).ToArray();
        var readiness = await db.AgentVerifications.AsNoTracking()
            .Where(v => v.NodeId == instance.NodeId && ids.Contains(v.OperationId))
            .Select(v => new { v.OperationId, v.Readiness }).ToDictionaryAsync(v => v.OperationId, v => v.Readiness, token);
        var items = page.Take(q.Limit).Select(row =>
        {
            var plan = JsonSerializer.Deserialize<ServiceActionPlan>(row.Plan)!;
            var target = plan.Targets[0];
            var match = q.ServiceId == null ? target : plan.Targets.Single(t => t.ServiceId == q.ServiceId);
            return new ServiceHistoryItem(row.OperationId, DateTimeOffset.FromUnixTimeMilliseconds(row.AcceptedMs),
                row.Action, target.ServiceId, target.Name, match.ServiceId, match.Name, row.State, row.Reason)
                { Readiness = readiness.GetValueOrDefault(row.OperationId) };
        }).ToArray();
        return new(q.RequestId, new(items, page.Length > q.Limit
            ? Next(cursor, items[^1].AcceptedUtc.ToUnixTimeMilliseconds(), items[^1].OperationId) : null), null);
    }

    public async Task<Reply<AuditSearchPage>> Search(Guid actor, AuditSearchQuery q, CancellationToken token)
    {
        if (!Valid(q.FromUtc, q.UntilUtc, q.Limit) || q.Action is { Length: 0 or > 128 } ||
            q.Outcome is { Length: 0 or > 128 } || q.OperationId.HasValue && !q.OperatorId.HasValue ||
            q.OperatorId == Guid.Empty || q.OperationId == Guid.Empty)
            return new(q.RequestId, null, new("InvalidRequest"));
        var cursor = Cursor(actor, q with { RequestId = default, Continuation = null });
        if (!Read(cursor, q.Continuation, out var end)) return new(q.RequestId, null, new("InvalidCursor"));

        await using var db = await factory.CreateDbContextAsync(token);
        var rows = db.Audit.AsNoTracking().Where(a => a.OccurredUtc >= q.FromUtc.UtcDateTime &&
            a.OccurredUtc < q.UntilUtc.UtcDateTime);
        if (q.OperatorId.HasValue) rows = rows.Where(a => a.OperatorId == q.OperatorId);
        if (q.OperationId.HasValue) rows = rows.Where(a => a.OperationId == q.OperationId);
        if (q.Action != null) rows = rows.Where(a => a.Action == q.Action);
        if (q.Outcome != null) rows = rows.Where(a => a.Outcome == q.Outcome);
        if (end != null)
        {
            var time = new DateTime(end.Ticks, DateTimeKind.Utc);
            rows = rows.Where(a => a.OccurredUtc < time || a.OccurredUtc == time && a.Id.CompareTo(end.Id) < 0);
        }
        var page = await rows.OrderByDescending(a => a.OccurredUtc).ThenByDescending(a => a.Id)
            .Take(q.Limit + 1).ToArrayAsync(token);
        var items = page.Take(q.Limit).Select(a => new AuditSearchItem(a.Id,
            DateTime.SpecifyKind(a.OccurredUtc, DateTimeKind.Utc), a.OperatorId, a.Action, a.Outcome,
            a.RequestId, a.OperationId)).ToArray();
        return new(q.RequestId, new(items, page.Length > q.Limit
            ? Next(cursor, items[^1].OccurredUtc.UtcTicks, items[^1].EventId) : null), null);
    }
}
