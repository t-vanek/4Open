using System.Text.Json;
using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.EntityFrameworkCore;
using FourOpen.Orchestrator.Core.Control;
using FourOpen.Orchestrator.Core.Net;

namespace FourOpen.Orchestrator.Host;

public sealed record SearchItems(string Connection, FindItemsQuery Request);
public sealed record PlanAnnouncement(string Connection, PreviewAnnouncementQuery Request);
public sealed record PostAnnouncement(string Connection, SendAnnouncementCommand Request);
public sealed record InspectGame(string Connection, OperationQuery Request);

public static class GameCommandHandler
{
    public static Task<Reply<ItemSearchResult>> Handle(SearchItems message, GameCommands games, CancellationToken token)
        => games.Find(message.Connection, message.Request, token);
    public static Task<Reply<AnnouncementPreview>> Handle(PlanAnnouncement message, GameCommands games, CancellationToken token)
        => games.Preview(message.Connection, message.Request, token);
    public static Task<Reply<GameOperation>> Handle(PostAnnouncement message, GameCommands games, CancellationToken token)
        => games.Send(message.Connection, message.Request, token);
    public static Task<Reply<GameOperation>> Handle(InspectGame message, GameCommands games, CancellationToken token)
        => games.Inspect(message.Connection, message.Request, token);
}

public sealed class GameCommands(Sessions sessions, Accounts accounts, AccessPolicy policy,
    IDbContextFactory<ControlDb> factory, ControlMailbox mailbox, TimeProvider clock)
{
    private sealed record Plan(Operator Owner, PreviewAnnouncementQuery Query, DateTimeOffset Expires, GameRoute[] Routes);
    private readonly Dictionary<Guid, Plan> _plans = [];
    private readonly SemaphoreSlim _writer = new(1, 1);

    private async Task<Operator?> Authorize(string connection, string permission, CancellationToken token)
        => sessions.Authorize(connection) is { } op && policy.Can(op, permission) &&
            await accounts.IsCurrent(op, token) ? op : null;

    private static bool Valid(string text, int limit) =>
        text.Length <= limit && text.All(c => c <= 255 && !char.IsControl(c));

    internal async Task<Reply<ItemSearchResult>> Find(string connection, FindItemsQuery query, CancellationToken token)
    {
        Reply<ItemSearchResult> Fail(string code) => new(query.RequestId, null, new(code));
        string name = query.Name ?? "";
        if (query.RequestId == Guid.Empty || query.GroupId == 0 || !Valid(name, 128) ||
            query.ItemId == 0 && string.IsNullOrWhiteSpace(name)) return Fail("InvalidRequest");
        var op = await Authorize(connection, AccessPolicy.Search, token);
        bool Allowed() => op != null && sessions.Authorize(connection) == op && policy.Can(op, AccessPolicy.Search)
            && policy.InGroup(op, query.GroupId);
        if (!Allowed()) return Fail("Forbidden");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var pending = await mailbox.ExecuteAsync(s => Allowed()
            ? s.SearchWorlds(query.GroupId, query.ItemId, name, deadline.Token) : null, deadline.Token);
        if (pending == null) return Fail("Forbidden");
        if (pending.Length == 0) return Fail("WorldUnavailable");
        var results = await Task.WhenAll(pending);
        if (await Authorize(connection, AccessPolicy.Search, token) != op || !Allowed()) return Fail("Forbidden");
        return new(query.RequestId, new(query.GroupId, results.Select(r => new WorldItems(r.WorldId, r.Outcome,
            r.Items.Select(i => new ItemMatch(i.Id, i.State, i.Name)).ToArray())).ToArray()), null);
    }

    private bool CanPost(Operator op, PreviewAnnouncementQuery query) =>
        policy.Can(op, AccessPolicy.Announce) && (query.AllGroups
            ? policy.Can(op, AccessPolicy.AnnounceAll) : policy.InGroup(op, query.GroupId!.Value));

    private byte[] Groups(ControlService service, Operator op, PreviewAnnouncementQuery query) =>
        service.GameGroups().Where(g => (query.AllGroups || g == query.GroupId) && policy.InGroup(op, g)).ToArray();

    private static AnnouncementTarget Target(GameRoute route) => new(route.Group, route.ServiceId, route.Kind);

    internal async Task<Reply<AnnouncementPreview>> Preview(string connection, PreviewAnnouncementQuery query, CancellationToken token)
    {
        Reply<AnnouncementPreview> Fail(string code) => new(query.RequestId, null, new(code));
        if (query.RequestId == Guid.Empty || query.AllGroups == query.GroupId.HasValue || query.GroupId == 0 ||
            string.IsNullOrWhiteSpace(query.Text) || !Valid(query.Text, 1024)) return Fail("InvalidRequest");
        var op = await Authorize(connection, AccessPolicy.Announce, token);
        if (op == null || !CanPost(op, query) || !policy.Can(op, AccessPolicy.GameOperations)) return Fail("Forbidden");
        var routes = await mailbox.ExecuteAsync(s => s.ResolveAnnouncements(Groups(s, op, query)), token);
        if (routes.Length == 0) return Fail("NoTargets");
        if (!CanPost(op, query) || routes.Any(r => !policy.InGroup(op, r.Group))) return Fail("Forbidden");
        lock (_plans)
        {
            var now = clock.GetUtcNow();
            foreach (var key in _plans.Where(k => k.Value.Expires <= now).Select(k => k.Key).ToArray())
                _plans.Remove(key);
            if (_plans.Count >= 256 || _plans.Values.Count(p => p.Owner.Id == op.Id) >= 16) return Fail("Busy");
            var id = Guid.NewGuid();
            var expires = now.AddSeconds(60);
            _plans.Add(id, new(op, query, expires, routes));
            return new(query.RequestId, new(id, expires, query.Text, routes.Select(Target).ToArray()), null);
        }
    }

    private bool Visible(Operator op, GameDelivery[] deliveries) =>
        policy.Can(op, AccessPolicy.GameOperations) && deliveries.All(d => policy.InGroup(op, d.Target.GroupId));

    private static Reply<GameOperation> Fail(Guid request, string code) => new(request, null, new(code));

    private async Task<Reply<GameOperation>> Read(ControlDb db, Operator op, Guid request, Guid operation,
        Guid? preview, CancellationToken token)
    {
        var row = await (from report in db.GameReports
            join receipt in db.Receipts on new { report.OperatorId, report.OperationId }
                equals new { receipt.OperatorId, receipt.OperationId }
            where report.OperatorId == op.Id && report.OperationId == operation
            select new { report.PreviewId, report.Deliveries, receipt.State, receipt.Reason }).SingleOrDefaultAsync(token);
        if (row == null) return Fail(request, preview.HasValue ? "OperationConflict" : "NotFound");
        if (preview.HasValue && preview != row.PreviewId) return Fail(request, "OperationConflict");
        var deliveries = JsonSerializer.Deserialize<GameDelivery[]>(row.Deliveries)!;
        if (!Visible(op, deliveries)) return Fail(request, "Forbidden");
        return new(request, new(operation, row.State, row.Reason, deliveries), null);
    }

    internal async Task<Reply<GameOperation>> Inspect(string connection, OperationQuery query, CancellationToken token)
    {
        if (query.RequestId == Guid.Empty || query.OperationId == Guid.Empty) return Fail(query.RequestId, "InvalidRequest");
        var op = await Authorize(connection, AccessPolicy.GameOperations, token);
        if (op == null) return Fail(query.RequestId, "Forbidden");
        await using var db = await factory.CreateDbContextAsync(token);
        return await Read(db, op, query.RequestId, query.OperationId, null, token);
    }

    internal async Task<Reply<GameOperation>> Send(string connection, SendAnnouncementCommand cmd, CancellationToken token)
    {
        Guid id = cmd.RequestId;
        if (id == Guid.Empty || cmd.OperationId == Guid.Empty || cmd.PreviewId == Guid.Empty)
            return Fail(id, "InvalidRequest");
        if (!await _writer.WaitAsync(TimeSpan.FromSeconds(2), token)) return Fail(id, "Busy");
        try
        {
            var op = await Authorize(connection, AccessPolicy.Announce, token);
            if (op == null || !policy.Can(op, AccessPolicy.GameOperations)) return Fail(id, "Forbidden");
            await using var db = await factory.CreateDbContextAsync(token);
            if (await db.Receipts.AnyAsync(r => r.OperatorId == op.Id && r.OperationId == cmd.OperationId, token))
                return await Read(db, op, id, cmd.OperationId, cmd.PreviewId, token);
            Plan? plan;
            lock (_plans) _plans.TryGetValue(cmd.PreviewId, out plan);
            if (plan == null || plan.Owner != op || plan.Expires <= clock.GetUtcNow()) return Fail(id, "PreviewExpired");
            var deliveries = plan.Routes.Select(r => new GameDelivery(Target(r),
                r.ServiceId.HasValue ? "Unknown" : "Unavailable")).ToArray();
            if (!CanPost(op, plan.Query) || !Visible(op, deliveries)) return Fail(id, "Forbidden");

            var receipt = new Receipt { OperatorId = op.Id, OperationId = cmd.OperationId,
                Command = $"Announcement/{cmd.PreviewId:D}", State = "Accepted" };
            var report = new GameReport { OperatorId = op.Id, OperationId = cmd.OperationId,
                PreviewId = cmd.PreviewId, Deliveries = JsonSerializer.Serialize(deliveries) };
            db.AddRange(receipt, report);
            await db.SaveChangesAsync(token);
            lock (_plans) _plans.Remove(cmd.PreviewId);

            // The durable intent survives a lost client. Never retry a write with an uncertain outcome.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var ct = timeout.Token;
            bool StillAllowed() => sessions.Authorize(connection) == op && CanPost(op, plan.Query)
                && plan.Routes.All(r => policy.InGroup(op, r.Group)) && policy.Can(op, AccessPolicy.GameOperations)
                && plan.Expires > clock.GetUtcNow();
            string? rejection = null;
            Task<PacketWriteOutcome>[]? writes = null;
            try
            {
                if (!await accounts.IsCurrent(op, ct)) rejection = "Forbidden";
                else writes = await mailbox.ExecuteAsync(s =>
                {
                    if (sessions.Authorize(connection) != op || !CanPost(op, plan.Query) || !Visible(op, deliveries))
                        rejection = "Forbidden";
                    else if (plan.Expires <= clock.GetUtcNow()) rejection = "PreviewExpired";
                    else
                    {
                        var tasks = s.SendAnnouncements(plan.Routes, Groups(s, op, plan.Query), plan.Query.Text, ct, StillAllowed);
                        if (tasks != null) return tasks;
                        rejection = "TargetChanged";
                    }
                    return null;
                }, ct);
                if (writes != null) await Task.WhenAll(writes).WaitAsync(ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or System.Data.Common.DbException)
            {
                // A missing dispatch result cannot exclude a write. Preserve Unknown for every uncertain target.
            }
            for (int i = 0; i < deliveries.Length; i++)
            {
                if (!deliveries[i].Target.ServiceId.HasValue) continue;
                var outcome = rejection != null ? "NotSent" :
                    writes?[i] is { IsCompletedSuccessfully: true } done ? done.Result.ToString() : "Unknown";
                deliveries[i] = deliveries[i] with { Outcome = outcome };
            }
            receipt.Reason = rejection;
            receipt.State = rejection != null ? "Rejected" :
                deliveries.All(d => d.Outcome == "Sent") ? "Sent" :
                deliveries.Any(d => d.Outcome == "Sent") ? "Partial" :
                deliveries.Any(d => d.Outcome == "Unknown") ? "Unknown" : "Failed";
            report.Deliveries = JsonSerializer.Serialize(deliveries);
            using var save = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await db.SaveChangesAsync(save.Token);
            if (!Visible(op, deliveries)) return Fail(id, "Forbidden");
            return new(id, new(cmd.OperationId, receipt.State, receipt.Reason, deliveries), null);
        }
        finally { _writer.Release(); }
    }
}
