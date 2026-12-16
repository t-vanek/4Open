using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using FourOpen.Orchestrator.Data;
using Wolverine;

namespace FourOpen.Orchestrator.Host;

public sealed class ControlHub(Sessions sessions, Accounts accounts, AccessPolicy policy, Projection projection, IMessageBus bus, HistoryReader history,
    IDbContextFactory<ControlDb> factory, IConfiguration config, ILogger<ControlHub> log, AgentProbes? probes = null, AgentFleet? fleet = null, AgentControls? controls = null)
    : Hub<IAdminEventsV2>, IAdminHubV2
{
    private string Connection => Context.ConnectionId;

    public Task<Reply<SecurityPage>> OperatorSecurity(SecurityQuery request, [FromServices] OperatorSecurity security) =>
        Run<SecurityPage>(request?.RequestId, (op, ct) => security.Execute(op, request!, ct));
    private static Reply<T> Fail<T>(Guid id, string code) where T : class => new(id, null, new(code));

    private AgentRuntime? Selected => fleet?.Find(sessions.Target(Connection));

    public async Task<Reply<AgentDirectory>> ListAgentNodes(Query request)
    {
        var id = request?.RequestId ?? Guid.Empty;
        if (id == Guid.Empty) return Fail<AgentDirectory>(id, "InvalidRequest");
        if (fleet == null || Context.Items.ContainsKey("opened") || Accounts.Validate(Context.User) is not { } op ||
            !await accounts.IsCurrent(op, Context.ConnectionAborted)) return Fail<AgentDirectory>(id, "Forbidden");
        var choices = fleet.Nodes.Where(n => policy.CanUseNode(op, n.Options.NodeId)).Select(n => n.Choice).ToArray();
        return choices.Length == 0 ? Fail<AgentDirectory>(id, "Forbidden") : new(id, new(choices), null);
    }

    public async Task<Reply<OpenedSession>> OpenSession(OpenSessionRequest request)
    {
        if (request == null) return Fail<OpenedSession>(default, "InvalidRequest");
        if (Context.Items.ContainsKey("opened")) return Fail<OpenedSession>(request.RequestId, "AlreadyLoggedIn");
        if (projection.Current is not { } snapshot) return Fail<OpenedSession>(request.RequestId, "NotReady");
        if (Accounts.Validate(Context.User) is not { } op || !await accounts.IsCurrent(op, Context.ConnectionAborted))
            return Fail<OpenedSession>(request.RequestId, "Forbidden");
        AgentRuntime? node = null;
        if (fleet != null)
        {
            if (request.Target == null) return Fail<OpenedSession>(request.RequestId, "AgentSelectionRequired");
            node = fleet.Find(request.Target);
            if (node == null || !policy.CanUseNode(op, node.Options.NodeId))
                return Fail<OpenedSession>(request.RequestId, "Forbidden");
            if (node.Current is not { } scoped) return Fail<OpenedSession>(request.RequestId, "NotReady");
            snapshot = InstanceMonitoring.Filter(scoped, policy.ServiceGroups(op));
        }
        var result = sessions.Open(Connection, Context.User, request, snapshot, node?.Choice, node?.Options.EnableControl == true, node?.Options.EnableAutomation == true);
        if (result.Result is { } opened)
        {
            opened = opened with
            {
                SupportsRealms = true,
                SupportsDomainViews = (node != null || probes != null) && policy.CanReadAgent(op),
                SupportsInstance = (node != null || probes != null) && policy.CanReadAgent(op)
            };
            Context.Items["opened"] = true;
            if (node != null && opened.SupportsServicePlans) Context.Items["control"] = true;
            if (node != null) Context.Items["scope"] = (opened.SessionId, node.Options.NodeId);
            if (probes != null && policy.CanReadAgent(op))
                opened = opened with { SupportsAgentDiagnostics = true };
            result = result with { Result = opened };
        }
        return result;
    }

    private async Task<Reply<T>> Run<T>(Guid? request, Func<Operator, CancellationToken, Task<Reply<T>>> execute, bool nodeSafe = false)
        where T : class
    {
        if (request is not { } id || id == Guid.Empty) return Fail<T>(default, "InvalidRequest");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Context.ConnectionAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            Activity.Current?.SetTag("control.request_id", id.ToString());
            Operator op;
            using (new ControlTelemetry.Timer("authorization"))
            {
                if (fleet != null && (!nodeSafe || Selected == null) ||
                    sessions.Authorize(Connection) is not { } current || !policy.Can(current, AccessPolicy.Read) ||
                    !await accounts.IsCurrent(current, timeout.Token)) return Fail<T>(id, "Forbidden");
                op = current;
            }
            using var execution = new ControlTelemetry.Timer("execute");
            return await execute(op, timeout.Token);
        }
        catch (Exception ex)
        {
            var reason = ControlTelemetry.Failure(ex, Context.ConnectionAborted.IsCancellationRequested, timeout.IsCancellationRequested);
            log.LogWarning("Request {RequestId} failed in {Reason} ({Error}).", id, reason, ex.GetType().Name);
            return Fail<T>(id, "DependencyUnavailable");
        }
    }

    public Task<Reply<RealmDirectory>> GetRealm(RealmQuery request) =>
        Run<RealmDirectory>(request?.RequestId, async (op, token) =>
        {
            var id = request!.RequestId;
            var node = Selected;
            var view = fleet == null ? projection.Current : node?.Current;
            if (!RealmReader.Visible(view, policy.ServiceGroups(op), request.Group))
                return Fail<RealmDirectory>(id, "Forbidden");
            var directory = await RealmReader.Read(config, node?.Options.NodeId, request.Group, log, token);
            return new Reply<RealmDirectory>(id, directory, null);
        }, nodeSafe: true);

    public Task<Reply<Snapshot>> GetSnapshot(Query request) =>
        Run<Snapshot>(request?.RequestId, (op, _) => Task.FromResult((fleet == null ? projection.Current :
            Selected?.Current is { } view ? InstanceMonitoring.Filter(view, policy.ServiceGroups(op)) : null) is { } state
            ? new Reply<Snapshot>(request!.RequestId, state, null) : Fail<Snapshot>(request!.RequestId, "NotReady")), nodeSafe: true);

    public async Task<Reply<InstanceOverview>> GetInstanceOverview(Query request)
    {
        var response = await GetInstance(request);
        return new(response.RequestId, response.Result is { } data ? InstanceOverview.From(data) : null, response.Error);
    }

    public Task<Reply<InfrastructureOverview>> GetInfrastructure(Query request) =>
        Run<InfrastructureOverview>(request?.RequestId, (op, _) =>
        {
            var id = request!.RequestId;
            var handler = fleet == null ? probes : Selected?.Probes;
            return Task.FromResult(handler == null || !policy.CanReadAgent(op)
                ? Fail<InfrastructureOverview>(id, "Forbidden")
                : new Reply<InfrastructureOverview>(id, handler.GetInfrastructure(), null));
        }, nodeSafe: true);

    public Task<Reply<InstanceSnapshot>> GetInstance(Query request) =>
        Run<InstanceSnapshot>(request?.RequestId, async (op, token) =>
        {
            var id = request!.RequestId;
            var handler = fleet == null ? probes : Selected?.Probes;
            if (handler == null || !policy.CanReadAgent(op)) return Fail<InstanceSnapshot>(id, "Forbidden");
            if (projection.Current is not { } source) return Fail<InstanceSnapshot>(id, "NotReady");
            await using var db = await factory.CreateDbContextAsync(token);
            var view = await handler.GetInstance(db, source, policy.ServiceGroups(op), token);
            return view == null ? Fail<InstanceSnapshot>(id, "NotReady") : new(id, view, null);
        }, nodeSafe: true);

    public Task<Reply<AgentDiagnosticsPage>> GetAgentDiagnostics(AgentDiagnosticsQuery request) =>
        Run<AgentDiagnosticsPage>(request?.RequestId, async (op, token) =>
        {
            var id = request!.RequestId;
            var handler = fleet == null ? probes : Selected?.Probes;
            if (handler == null || !policy.CanReadAgent(op)) return Fail<AgentDiagnosticsPage>(id, "Forbidden");
            if (request.OperationId == Guid.Empty) return Fail<AgentDiagnosticsPage>(id, "InvalidRequest");
            await using var db = await factory.CreateDbContextAsync(token);
            var page = await handler.Describe(db, request.OperationId, token, projection.Current);
            if (page.Instance is { } inventory && policy.ServiceGroups(op) is { } groups)
                page = page with { Instance = inventory with
                {
                    Services = inventory.Services.Where(s => groups.Contains(s.Group)).ToArray()
                }};
            return new(id, page, null);
        }, nodeSafe: true);

    public Task<Reply<AgentProbeItem>> RequestAgentProbe(AgentProbeRequest request) =>
        Run<AgentProbeItem>(request?.RequestId, async (op, token) =>
        {
            var handler = fleet == null ? probes : Selected?.Probes;
            if (handler == null || !policy.CanReadAgent(op) || !policy.Can(op, AccessPolicy.AgentProbe))
                return Fail<AgentProbeItem>(request!.RequestId, "Forbidden");
            await using var db = await factory.CreateDbContextAsync(token);
            return await handler.Submit(db, request!, op.Id, token);
        }, nodeSafe: true);

    public Task<Reply<Health>> Probe(Query request) =>
        Run<Health>(request?.RequestId, (_, _) => Task.FromResult(new Reply<Health>(request!.RequestId,
            new(projection.Current!.Cursor.ServerEpoch, DateTimeOffset.UtcNow, projection.LastCycle), null)), nodeSafe: true);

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

    private bool Remote => fleet != null && controls != null && Context.Items.ContainsKey("control");

    public Task<Reply<ServiceActionPlan>> PreviewServiceAction(ServiceActionQuery request) =>
        Run<ServiceActionPlan>(request?.RequestId, (op, token) =>
            Remote ? controls!.Preview(Selected!, Connection, op, request!, token) :
            request!.Agent != null || request.RegisteredId != null ||
            !policy.Can(op, AccessPolicy.Operations) || !policy.CanService(op, request!.Action)
                ? Task.FromResult(Fail<ServiceActionPlan>(request!.RequestId, "Forbidden"))
                : bus.InvokeAsync<Reply<ServiceActionPlan>>(new PlanService(Connection, request!, Stopwatch.GetTimestamp()), token), nodeSafe: Remote);

    public Task<Reply<Operation>> ExecuteServiceAction(ConfirmServiceAction request) =>
        Run<Operation>(request?.RequestId, (op, token) => Remote ? controls!.Submit(Selected!, Connection, op, request!, token) :
            !policy.Can(op, AccessPolicy.Operations)
            ? Task.FromResult(Fail<Operation>(request!.RequestId, "Forbidden"))
            : bus.InvokeAsync<Reply<Operation>>(new SubmitService(Connection, request!, Stopwatch.GetTimestamp()), token), nodeSafe: Remote);

    public Task<Reply<ServiceActionReport>> GetServiceActionReport(OperationQuery request) =>
        Run<ServiceActionReport>(request?.RequestId, async (op, token) =>
        {
            var id = request!.RequestId;
            if (Remote) return await controls!.Report(Selected!, op, request!, token);
            if (!policy.Can(op, AccessPolicy.Operations)) return Fail<ServiceActionReport>(id, "Forbidden");
            if (request.OperationId == Guid.Empty) return Fail<ServiceActionReport>(id, "InvalidRequest");
            await using var db = await factory.CreateDbContextAsync(token);
            var pair = await (from r in db.ServiceActionReports
                join receipt in db.Receipts on new { r.OperatorId, r.OperationId } equals new { receipt.OperatorId, receipt.OperationId }
                where r.OperatorId == op.Id && r.OperationId == request.OperationId
                select new { Record = r, Receipt = receipt }).SingleOrDefaultAsync(token);
            if (pair == null) return Fail<ServiceActionReport>(id, "NotFound");
            if (pair.Receipt.Reason == "InvalidPlan") return Fail<ServiceActionReport>(id, "InvalidPlan");
            return new(id, Commands.Report(pair.Record, pair.Receipt.Result()), null);
        }, nodeSafe: Remote);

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
            if (Remote)
            {
                var response = await controls!.Report(Selected!, op, request!, token);
                return new(response.RequestId, response.Result?.Result, response.Error);
            }
            if (!policy.Can(op, AccessPolicy.Operations)) return Fail<Operation>(request!.RequestId, "Forbidden");
            if (request!.OperationId == Guid.Empty) return Fail<Operation>(request.RequestId, "InvalidRequest");
            await using var db = await factory.CreateDbContextAsync(token);
            var receipt = await db.Receipts.FindAsync([op.Id, request.OperationId], token);
            return receipt == null || receipt.Command.StartsWith("Announcement/", StringComparison.Ordinal) ? Fail<Operation>(request.RequestId, "NotFound") :
                new(request.RequestId, receipt.Result(), null);
        }, nodeSafe: Remote);

    public Task<Reply<ServiceHistoryPage>> ListMyServiceActions(ServiceHistoryQuery request) =>
        Run<ServiceHistoryPage>(request?.RequestId, (op, token) => policy.Can(op, AccessPolicy.Operations)
            ? Remote ? history.List(op.Id, request!, token, Selected!.Choice.Target, policy.ServiceGroups(op))
                : history.List(op.Id, request!, token)
            : Task.FromResult(Fail<ServiceHistoryPage>(request!.RequestId, "Forbidden")), nodeSafe: Remote);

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
