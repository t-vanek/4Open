using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Client;

public static class OperationImpactEvaluator
{
    // Keep the host's reading until the independent monitoring stream catches up.
    // The returned projection is for display only. Never change the signed-off plan.
    public static ServiceActionTarget Latest(MonitoringFrame frame, ServiceActionTarget target)
    {
        if (frame.Source == MonitoringSource.Live && target.Connected &&
            frame.Services.TryGetValue(target.ServiceId, out var service) && service.LinkState == "Connected" &&
            service.LinkGeneration == target.LinkGeneration)
        {
            var connected = service.ConnectedAtUtc;
            if (frame.Samples.TryGetValue(target.ServiceId, out var sample) &&
                sample.LinkGeneration == target.LinkGeneration && (connected == null || sample.ReceivedAt >= connected) &&
                (target.MeasuredAtUtc == null || sample.ReceivedAt >= target.MeasuredAtUtc) &&
                OperationImpact.IsFresh(sample.ReceivedAt, frame.ServerNow))
                return target with
                {
                    Users = target.Activity == ServiceActivity.Players ? sample.Users : null,
                    Connections = target.Activity == ServiceActivity.Connections ? sample.Sessions : null,
                    MeasuredAtUtc = sample.ReceivedAt
                };

            if (target.MeasuredAtUtc is { } time && (connected == null || time >= connected) &&
                OperationImpact.IsFresh(time, frame.ServerNow)) return target;
        }
        return target with { Users = null, Connections = null, MeasuredAtUtc = null };
    }
}
