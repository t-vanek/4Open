using System.Diagnostics;
using Microsoft.AspNetCore.SignalR;

namespace FourOpen.Orchestrator.Host;

public sealed class AuditFilter(AuditLog audit, ILogger<AuditFilter> log) : IHubFilter
{
    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocation,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var started = Stopwatch.GetTimestamp();
        string method = invocation.HubMethodName;
        using var span = ControlTelemetry.Source.StartActivity("control." + method, ActivityKind.Server);
        var actor = Accounts.Validate(invocation.Context.User);
        IReply? reply = null;
        Guid? operation = invocation.HubMethodArguments.FirstOrDefault() switch
        {
            ConfirmServiceAction confirmation => confirmation.OperationId,
            AgentProbeRequest probe => probe.OperationId, AgentDiagnosticsQuery query => query.OperationId,
            SendAnnouncementCommand a => a.OperationId,
            SetAutoStartCommand c => c.OperationId, ServiceCommand c => c.OperationId, OperationQuery q => q.OperationId, _ => null
        };
        try
        {
            reply = (IReply?)await next(invocation);
            return reply;
        }
        finally
        {
            // No arguments, credentials, exception text or user-controlled strings in telemetry.
            var result = reply == null ? "Error" : reply.Error?.Code ?? "Handled";
            span?.SetTag("control.request_id", reply?.RequestId.ToString());
            span?.SetTag("control.operation_id", operation?.ToString());
            try
            {
                using var phase = new ControlTelemetry.Timer("audit");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var action = invocation.Context.Items.TryGetValue("scope", out var scope) && scope is ValueTuple<Guid, Guid> target
                    ? $"{method}/{target.Item1:N}/{target.Item2:N}" : method;
                await audit.Write(new(actor?.Id, action, result, reply?.RequestId, operation), timeout.Token);
            }
            catch (Exception ex)
            {
                result = "AuditFailed";
                span?.SetStatus(ActivityStatusCode.Error);
                log.LogError("RPC audit failed for {Method} request {RequestId} operation {OperationId} ({Reason})",
                    method, reply?.RequestId, operation, ControlTelemetry.Failure(ex));
                // ExecuteServiceAction already saved the receipt and audit atomically. A failed
                // supplementary RPC audit must never hide that result or replace an earlier exception.
                if (reply != null && !(method == nameof(IAdminHubV2.RequestAgentProbe) &&
                    reply is Reply<AgentProbeItem> { Result: not null }) && !(method == nameof(IAdminHubV2.ExecuteServiceAction) &&
                    reply is Reply<Operation> { Result: not null })) throw;
            }
            finally
            {
                span?.SetTag("control.result", result);
                ControlTelemetry.Requests.Add(1, new("method", method), new("result", result));
                ControlTelemetry.Duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    new KeyValuePair<string, object?>("method", method));
            }
        }
    }

    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        await next(context);
        ControlTelemetry.Connections.Add(1);
    }

    public async Task OnDisconnectedAsync(HubLifetimeContext context, Exception? error,
        Func<HubLifetimeContext, Exception?, Task> next)
    {
        ControlTelemetry.Connections.Add(-1);
        await next(context, error);
        await audit.Write(new(Accounts.Validate(context.Context.User)?.Id, "Disconnect", error == null ? "Closed" : "Interrupted"));
    }
}
