namespace FourOpen.Orchestrator.Contracts.V2;

/// <summary>Shared preview rules. The host checks these independently before dispatch.</summary>
public static class OperationImpact
{
    public static uint? Count(ServiceActionTarget target) => target.Activity switch
    {
        ServiceActivity.Connections => target.Connections,
        ServiceActivity.Players => target.Users,
        _ => null
    };

    public static bool IsFresh(DateTimeOffset sample, DateTimeOffset now) =>
        sample <= now && now - sample <= TimeSpan.FromSeconds(5);

    public static bool RequiresNewPreview(string action, uint? previous, uint? current) =>
        action is "Stop" or "Restart" &&
        (previous.HasValue && !current.HasValue || previous == 0 && current > 0);
}
