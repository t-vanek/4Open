namespace FourOpen.Orchestrator.Contracts.V2;

public static class WorldRegistration
{
    // Use the time the poll left 4OpenOrchestrator as a conservative lower bound. A delayed response
    // must not establish registration for a map that reconnected while the poll was in flight.
    public static bool IsCurrent(Service world, ServiceSample? sample, DateTimeOffset now,
        DateTimeOffset? mapConnectedAt = null)
    {
        if (sample?.RegisteredMaps == null || sample.ServiceId != world.Id || world.LinkState != "Connected" ||
            world.LinkGeneration is not > 0 || sample.LinkGeneration != world.LinkGeneration ||
            sample.ReceivedAt > now || sample.PingMs > 5000) return false;
        var roundTrip = TimeSpan.FromMilliseconds(sample.PingMs);
        return now - sample.ReceivedAt + roundTrip <= TimeSpan.FromSeconds(5) &&
            !(sample.ReceivedAt - world.ConnectedAtUtc < roundTrip || sample.ReceivedAt - mapConnectedAt < roundTrip);
    }
}
