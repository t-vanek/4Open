using System.Text.Json;
using System.Text.Json.Serialization;
using FourOpen.Game.Configuration;

namespace FourOpen.Orchestrator.Host.Infrastructure;

/// <summary>Explicitly mounted by the isolated Game Host lab only. No configuration
/// switch, pilot manifest or incoming request can enable this route on a v1 host.</summary>
internal static class GameWorldEndpoints
{
    private sealed record Draft(string Yaml);
    private sealed record HostDraft(string Yaml, string Service);
    private sealed record Confirmation(Guid PlanId, string Approval);
    private sealed record Verification(Guid PlanId);
    private sealed record Step(string Node, string Service, long Generation, string ContainerId, Guid ProcessId,
        Guid OperationId, string? Outcome);
    private sealed record View(Guid PlanId, Guid OperatorId, string Environment, string World, long Revision,
        DateTimeOffset ExpiresAt, string Phase, Step[] Targets,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Approval = null);

    private static readonly JsonSerializerOptions Input = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 3
    };

    private static async Task<T> Read<T>(HttpContext ctx) where T : class =>
        await ctx.Request.ReadFromJsonAsync<T>(Input, ctx.RequestAborted) ?? throw new JsonException();

    private static View Present(RestartDetail detail, bool preview = false)
    {
        var plan = detail.Plan;
        var scope = plan.Targets[0].Route.Service.Scope;
        var targets = plan.Targets.Select((t, i) => new Step(t.Route.Link.NodeId, t.Route.Service.Id, t.Route.Generation,
            t.Route.ContainerId, t.Route.ProcessId, t.OperationId, detail.Steps[i].Outcome?.ToString())).ToArray();
        return new(plan.PlanId, plan.OperatorId, scope.Environment, scope.World, plan.Revision,
            plan.ExpiresAt, detail.Phase, targets, preview ? plan.Approval : null);
    }

    internal static void Map(WebApplication app, GameHostRestarts restarts, string yaml,
        PopulationQueries? population = null)
    {
        var access = app.Services.GetRequiredService<DeploymentAccess>();
        var audit = app.Services.GetRequiredService<AuditLog>();
        var group = app.MapGroup("/infrastructure/v2/game-hosts").RequireAuthorization();
        static Operator Actor(HttpContext ctx) => (Operator)ctx.Items[typeof(Operator)]!;
        async Task<bool> Allowed(HttpContext ctx) =>
            Accounts.Validate(ctx.User) is { } current && current == Actor(ctx) &&
            await access.Allowed(current, false, ctx.RequestAborted);

        group.AddEndpointFilter(async (invocation, next) =>
        {
            var ctx = invocation.HttpContext;
            ctx.Response.Headers.CacheControl = "no-store";
            if (Accounts.Validate(ctx.User) is not { } op) return Results.Forbid();
            ctx.Items[typeof(Operator)] = op;
            if (!await Allowed(ctx)) return Results.Forbid();
            if (HttpMethods.IsPost(ctx.Request.Method) && !ctx.Request.HasJsonContentType())
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            try
            {
                var response = await next(invocation);
                // A late revocation cannot undo a dispatched operation. Keep its receipt
                // for recovery, but never disclose the new inventory to a revoked account.
                return await Allowed(ctx) ? response : Results.Forbid();
            }
            catch (UnauthorizedAccessException) { return Results.Forbid(); }
            catch (JsonException) { return Results.BadRequest(new { error = "Invalid Game Host request." }); }
            catch (InvalidDataException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (InvalidOperationException)
            {
                return Results.Conflict(new { error = "Plan unavailable. Review status and unresolved operations." });
            }
            catch (IOException)
            {
                return Results.Conflict(new { error = "Restart journal busy or unavailable. Check status before continuing." });
            }
        });

        group.MapGet("/draft", (HttpContext ctx) =>
            Results.Text(restarts.Draft(Actor(ctx).Id, yaml), "application/yaml"));
        if (population != null)
        {
            var installed = GameWorldManifest.Read(yaml);
            group.MapGet("/population/{channel:int}", async (HttpContext ctx, int channel) =>
            {
                var actor = Actor(ctx).Id;
                _ = restarts.Draft(actor, yaml);
                if (channel is < 0 or > 255 || !installed.Spec.Channels.Contains((byte)channel))
                    return Results.BadRequest();
                var estimate = await population.ReadAsync(installed, (byte)channel, ctx.RequestAborted);
                _ = restarts.Draft(actor, yaml);
                return Results.Ok(estimate);
            });
        }
        group.MapGet("/history", (HttpContext ctx) =>
            restarts.History(Actor(ctx).Id).Select(detail => Present(detail)).ToArray());
        group.MapGet("/status/{id:guid}", (HttpContext ctx, Guid id) =>
            Present(restarts.History(Actor(ctx).Id, id).Single()));
        group.MapPost("/preview", (Func<HttpContext, Task<View>>)(ctx => Preview(ctx, single: false)));
        group.MapPost("/preview-host", (Func<HttpContext, Task<View>>)(ctx => Preview(ctx, single: true)));
        group.MapPost("/confirm", (Func<HttpContext, Task<View>>)(ctx => Run(ctx, verify: false)));
        group.MapPost("/verify", (Func<HttpContext, Task<View>>)(ctx => Run(ctx, verify: true)));

        async Task<View> Preview(HttpContext ctx, bool single)
        {
            var actor = Actor(ctx).Id;
            RestartPlan plan;
            if (single)
            {
                var request = await Read<HostDraft>(ctx);
                plan = restarts.PreviewHost(actor, request.Yaml, request.Service);
            }
            else plan = restarts.Preview(actor, (await Read<Draft>(ctx)).Yaml);
            await audit.Write(new(actor, "GameHost.Preview", "Prepared", operationId: plan.PlanId), ctx.RequestAborted);
            return Present(restarts.History(actor, plan.PlanId).Single(), preview: true);
        }

        async Task<View> Run(HttpContext ctx, bool verify)
        {
            var actor = Actor(ctx).Id;
            var confirm = verify ? null : await Read<Confirmation>(ctx);
            var id = confirm?.PlanId ?? (await Read<Verification>(ctx)).PlanId;
            var action = verify ? "GameHost.Verify" : "GameHost.Confirm";
            var request = Guid.NewGuid();
            // The central audit records who attempted a command, even when a plan
            // has gone stale. The SQLite restart ledger is authoritative per step.
            await audit.Write(new(actor, action, "Requested", request, id), ctx.RequestAborted);
            // A request interrupted between two steps may already have changed the
            // first target. Never report a blanket rejection for that case.
            var outcome = "Interrupted";
            try
            {
                if (confirm == null)
                    await restarts.VerifyAsync(actor, id, ctx.RequestAborted, () => Allowed(ctx));
                else
                    await restarts.ConfirmAsync(actor, id, confirm.Approval, ctx.RequestAborted, () => Allowed(ctx));
                var state = Present(restarts.History(actor, id).Single());
                outcome = state.Targets.All(t => t.Outcome == "Succeeded") ? "Succeeded" : state.Phase;
                return state;
            }
            catch (UnauthorizedAccessException)
            {
                outcome = "AccessDenied";
                throw;
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
            {
                outcome = "Conflict";
                throw;
            }
            finally
            {
                await audit.Write(new(actor, action, outcome, request, id));
            }
        }
    }
}
