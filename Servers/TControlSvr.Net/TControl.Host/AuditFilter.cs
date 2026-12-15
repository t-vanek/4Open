using System.Diagnostics;
using Microsoft.AspNetCore.SignalR;

namespace TControl.Host;

public sealed class AuditFilter(AuditLog audit) : IHubFilter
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
            span?.SetTag("control.result", result);
            ControlTelemetry.Requests.Add(1, new("method", method), new("result", result));
            ControlTelemetry.Duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                new KeyValuePair<string, object?>("method", method));
            await audit.Write(new(actor?.Id, method, result, reply?.RequestId, operation));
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
