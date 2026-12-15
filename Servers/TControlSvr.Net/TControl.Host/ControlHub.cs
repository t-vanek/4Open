using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using TControl.Data;
using Wolverine;

namespace TControl.Host;

public sealed class ControlHub(Sessions sessions, Accounts accounts, AccessPolicy policy, Projection projection, IMessageBus bus, HistoryReader history,
    IDbContextFactory<ControlDb> factory, IConfiguration config, ILogger<ControlHub> log)
    : Hub<IAdminEventsV2>, IAdminHubV2
{
    private string Connection => Context.ConnectionId;

    public Task<Reply<SecurityPage>> OperatorSecurity(SecurityQuery request, [FromServices] OperatorSecurity security) =>
        Run<SecurityPage>(request?.RequestId, (op, ct) => security.Execute(op, request!, ct));
    private static Reply<T> Fail<T>(Guid id, string code) where T : class => new(id, null, new(code));

    public async Task<Reply<OpenedSession>> OpenSession(OpenSessionRequest request)
    {
        if (request == null) return Fail<OpenedSession>(default, "InvalidRequest");
        if (Context.Items.ContainsKey("opened")) return Fail<OpenedSession>(request.RequestId, "AlreadyLoggedIn");
        if (projection.Current is not { } snapshot) return Fail<OpenedSession>(request.RequestId, "NotReady");
        if (Accounts.Validate(Context.User) is not { } op || !await accounts.IsCurrent(op, Context.ConnectionAborted))
            return Fail<OpenedSession>(request.RequestId, "Forbidden");
        var result = sessions.Open(Connection, Context.User, request, snapshot);
        if (result.Result != null) Context.Items["opened"] = true;
        return result;
    }

    private async Task<Reply<T>> Run<T>(Guid? request, Func<Operator, CancellationToken, Task<Reply<T>>> execute)
        where T : class
    {
        if (request is not { } id || id == Guid.Empty) return Fail<T>(default, "InvalidRequest");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Context.ConnectionAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            long start = Stopwatch.GetTimestamp();
            if (sessions.Authorize(Connection) is not { } op || !policy.Can(op, AccessPolicy.Read) || !await accounts.IsCurrent(op, timeout.Token))
                return Fail<T>(id, "Forbidden");
            ControlTelemetry.Phase("authorization", start);
            return await execute(op, timeout.Token);
        }
        catch (Exception ex)
        {
            log.LogWarning("Request {RequestId} failed ({Error}).", id, ex.GetType().Name);
            return Fail<T>(id, "DependencyUnavailable");
        }
    }

    public Task<Reply<Snapshot>> GetSnapshot(Query request) =>
        Run<Snapshot>(request?.RequestId, (_, _) => Task.FromResult(projection.Current is { } state
            ? new Reply<Snapshot>(request!.RequestId, state, null) : Fail<Snapshot>(request!.RequestId, "NotReady")));

    public Task<Reply<Health>> Probe(Query request) =>
        Run<Health>(request?.RequestId, (_, _) => Task.FromResult(new Reply<Health>(request!.RequestId,
            new(projection.Current!.Cursor.ServerEpoch, DateTimeOffset.UtcNow, projection.LastCycle), null)));

    public Task<Reply<PreVersionPage>> GetPreVersions(PreVersionQuery request) =>
        Run<PreVersionPage>(request?.RequestId, async (op, token) =>
        {
            var id = request!.RequestId;
            if (!policy.Can(op, AccessPolicy.Versions)) return Fail<PreVersionPage>(id, "Forbidden");
            int offset = 0;
            if (request.Continuation is { } cursor &&
                !int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out offset))
                return Fail<PreVersionPage>(id, "InvalidRequest");
            if (config["Control:Db:GlobalConnectionString"] is not { Length: > 0 } db)
                return Fail<PreVersionPage>(id, "DependencyUnavailable");
            var files = await new ControlDatabase(db).LoadPreVersionAsync(token);
            if (offset > files.Count) return Fail<PreVersionPage>(id, "InvalidRequest");
            var page = files.OrderBy(f => f.BetaVer).ThenBy(f => f.Path, StringComparer.Ordinal)
                .ThenBy(f => f.Name, StringComparer.Ordinal).Skip(offset).Take(100)
                .Select(f => new PreVersionFile(f.BetaVer, f.Path, f.Name, f.Size)).ToArray();
            int next = offset + page.Length;
            return new(id, new(page, next < files.Count ? next.ToString(CultureInfo.InvariantCulture) : null), null);
        });

    public Task<Reply<ItemSearchResult>> FindItems(FindItemsQuery request) =>
        Run<ItemSearchResult>(request?.RequestId, (_, token) => bus.InvokeAsync<Reply<ItemSearchResult>>(new SearchItems(Connection, request!), token));

    public Task<Reply<AnnouncementPreview>> PreviewAnnouncement(PreviewAnnouncementQuery request) =>
        Run<AnnouncementPreview>(request?.RequestId, (_, token) => bus.InvokeAsync<Reply<AnnouncementPreview>>(new PlanAnnouncement(Connection, request!), token));

    public Task<Reply<GameOperation>> SendAnnouncement(SendAnnouncementCommand request) =>
        Run<GameOperation>(request?.RequestId, (_, token) => bus.InvokeAsync<Reply<GameOperation>>(new PostAnnouncement(Connection, request!), token));

    public Task<Reply<GameOperation>> GetGameOperation(OperationQuery request) =>
        Run<GameOperation>(request?.RequestId, (_, token) => bus.InvokeAsync<Reply<GameOperation>>(new InspectGame(Connection, request!), token));

    public Task<Reply<ServiceActionPlan>> PreviewServiceAction(ServiceActionQuery request) =>
        Run<ServiceActionPlan>(request?.RequestId, (op, token) =>
            !policy.Can(op, AccessPolicy.Operations) || !policy.CanService(op, request!.Action)
                ? Task.FromResult(Fail<ServiceActionPlan>(request!.RequestId, "Forbidden"))
                : bus.InvokeAsync<Reply<ServiceActionPlan>>(new PlanService(Connection, request!, Stopwatch.GetTimestamp()), token));

    public Task<Reply<Operation>> ExecuteServiceAction(ConfirmServiceAction request) =>
        Run<Operation>(request?.RequestId, (op, token) => !policy.Can(op, AccessPolicy.Operations)
            ? Task.FromResult(Fail<Operation>(request!.RequestId, "Forbidden"))
            : bus.InvokeAsync<Reply<Operation>>(new SubmitService(Connection, request!, Stopwatch.GetTimestamp()), token));

    public Task<Reply<ServiceActionReport>> GetServiceActionReport(OperationQuery request) =>
        Run<ServiceActionReport>(request?.RequestId, async (op, token) =>
        {
            var id = request!.RequestId;
            if (!policy.Can(op, AccessPolicy.Operations)) return Fail<ServiceActionReport>(id, "Forbidden");
            if (request.OperationId == Guid.Empty) return Fail<ServiceActionReport>(id, "InvalidRequest");
            await using var db = await factory.CreateDbContextAsync(token);
            var pair = await (from r in db.ServiceActionReports
                join receipt in db.Receipts on new { r.OperatorId, r.OperationId } equals new { receipt.OperatorId, receipt.OperationId }
                where r.OperatorId == op.Id && r.OperationId == request.OperationId
                select new { Record = r, Receipt = receipt }).SingleOrDefaultAsync(token);
            return pair == null ? Fail<ServiceActionReport>(id, "NotFound") :
                new(id, Commands.Report(pair.Record, pair.Receipt.Result()), null);
        });

    // Old V2 calls must never bypass the reviewed plan. Raw CT_* is a separate protocol.
    public Task<Reply<Operation>> SetAutoStart(SetAutoStartCommand request) =>
        Run<Operation>(request?.RequestId, (op, _) => Task.FromResult(Fail<Operation>(request!.RequestId,
            !policy.Can(op, AccessPolicy.AutoStart) ? "Forbidden" : request.Enabled == null ? "InvalidRequest" : "PreviewRequired")));

    public Task<Reply<Operation>> ControlService(ServiceCommand request) =>
        Run<Operation>(request?.RequestId, (op, _) => Task.FromResult(Fail<Operation>(request!.RequestId,
            policy.CanService(op, request.Action) ? "PreviewRequired" : "Forbidden")));

    public Task<Reply<Operation>> GetOperation(OperationQuery request) =>
        Run<Operation>(request?.RequestId, async (op, token) =>
        {
            if (!policy.Can(op, AccessPolicy.Operations)) return Fail<Operation>(request!.RequestId, "Forbidden");
            if (request!.OperationId == Guid.Empty) return Fail<Operation>(request.RequestId, "InvalidRequest");
            await using var db = await factory.CreateDbContextAsync(token);
            var receipt = await db.Receipts.FindAsync([op.Id, request.OperationId], token);
            return receipt == null || receipt.Command.StartsWith("Announcement/", StringComparison.Ordinal) ? Fail<Operation>(request.RequestId, "NotFound") :
                new(request.RequestId, receipt.Result(), null);
        });

    public Task<Reply<ServiceHistoryPage>> ListMyServiceActions(ServiceHistoryQuery request) =>
        Run<ServiceHistoryPage>(request?.RequestId, (op, token) => policy.Can(op, AccessPolicy.Operations)
            ? history.List(op.Id, request!, token)
            : Task.FromResult(Fail<ServiceHistoryPage>(request!.RequestId, "Forbidden")));

    public Task<Reply<AuditSearchPage>> SearchAudit(AuditSearchQuery request) =>
        Run<AuditSearchPage>(request?.RequestId, (op, token) => policy.Can(op, AccessPolicy.Audit)
            ? history.Search(op.Id, request!, token)
            : Task.FromResult(Fail<AuditSearchPage>(request!.RequestId, "Forbidden")));

    public Task<Reply<AuditPage>> GetAudit(AuditQuery request) =>
        Run<AuditPage>(request?.RequestId, async (op, token) =>
        {
            if (!policy.Can(op, AccessPolicy.Audit)) return Fail<AuditPage>(request!.RequestId, "Forbidden");
            if (request!.Limit is < 1 or > 100) return Fail<AuditPage>(request.RequestId, "InvalidRequest");
            await using var db = await factory.CreateDbContextAsync(token);
            var events = await db.Audit.OrderByDescending(a => a.OccurredUtc).ThenByDescending(a => a.Id)
                .Take(request.Limit).Select(a => new AuditEvent(a.OccurredUtc, a.OperatorId, a.Action, a.Outcome,
                    a.RequestId, a.OperationId)).ToArrayAsync(token);
            return new(request.RequestId, new(events), null);
        });

    public Task<Reply<ClosedSession>> SuspendSession(Query request) => Detach(request, false);
    public Task<Reply<ClosedSession>> CloseSession(Query request) => Detach(request, true);

    private Task<Reply<ClosedSession>> Detach(Query request, bool release)
    {
        if (request == null || request.RequestId == Guid.Empty) return Task.FromResult(Fail<ClosedSession>(default, "InvalidRequest"));
        return Task.FromResult(sessions.Disconnect(Connection, release) is { } id
            ? new Reply<ClosedSession>(request.RequestId, new(id), null) : Fail<ClosedSession>(request.RequestId, "SessionExpired"));
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        sessions.Disconnect(Connection, false);
        return base.OnDisconnectedAsync(exception);
    }
}
