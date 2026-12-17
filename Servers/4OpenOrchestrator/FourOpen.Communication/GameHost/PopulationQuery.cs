namespace FourOpen.Communication.GameHost;

// Deliberately no individual player data, endpoint addresses or authority for a write.
// Channel is scoped by the installed world and by the authenticated connection.
public sealed record PopulationView(string Environment, string World, byte Channel, string Status,
    long? KnownPlayers, int? CoveredRegions, int? ExpectedRegions, long? OldestAgeMs)
{
    public static PopulationView Unknown(GameScope scope, byte channel) =>
        new(scope.Environment, scope.World, channel, "Unknown", null, null, null, null);

    public bool Matches(GameScope scope, byte channel) =>
        Environment == scope.Environment && World == scope.World && Channel == channel &&
        Status switch
        {
            "Unknown" => KnownPlayers == null && CoveredRegions == null && ExpectedRegions == null && OldestAgeMs == null,
            "Empty" => KnownPlayers == null && CoveredRegions == 0 && ExpectedRegions >= 0 && OldestAgeMs == null,
            "Complete" or "Partial" => KnownPlayers >= 0 && CoveredRegions > 0 && OldestAgeMs >= 0 &&
                (Status == "Complete" ? CoveredRegions == ExpectedRegions : CoveredRegions < ExpectedRegions),
            _ => false
        };
}

public sealed record PopulationQuery(ServiceRoute Target, byte Channel)
{
    // Both hops preserve the target including the actual process, generation and
    // Agent session. A new message ID is issued at each hop, with one correlation.
    public GameEnvelope Request(PeerIdentity from, PeerIdentity to, Guid correlation, DateTimeOffset deadline) =>
        new(GameWire.Version, "population.query", 1, from, to, Guid.NewGuid(), correlation, deadline,
            Target.AssignmentRevision, GameWire.WritePayload(this), Generation: Target.Generation);

    public static PopulationQuery Read(GameEnvelope request, ServiceRoute local)
    {
        if (request.Kind != "population.query" || request.Generation != local.Generation ||
            request.AssignmentRevision != local.AssignmentRevision || local.Service.Role != PeerRole.Population ||
            local.Capabilities != Capability.Population || local.Link.Agent.Scope != local.Service.Scope ||
            request.Source.Scope != local.Service.Scope ||
            !(request.Source.Role == PeerRole.Orchestrator && request.Target == local.Link.Agent ||
                request.Source == local.Link.Agent && request.Target == local.Service))
            throw new InvalidDataException("Stale Population request.");
        var query = GameWire.ReadPayload<PopulationQuery>(request);
        if (query.Target != local)
            throw new InvalidDataException("Population target changed.");
        return query;
    }

    private sealed record Answer(ServiceRoute Target, PopulationView View);

    public GameEnvelope Respond(GameEnvelope request, PopulationView view)
    {
        if (Read(request, Target) != this || !view.Matches(Target.Service.Scope, Channel))
            throw new InvalidDataException("Invalid Population state.");
        return new(GameWire.Version, "population.result", 1, request.Target, request.Source, Guid.NewGuid(),
            request.CorrelationId, request.Deadline, request.AssignmentRevision,
            GameWire.WritePayload(new Answer(Target, view)), Generation: request.Generation);
    }

    public PopulationView Receive(GameEnvelope request, GameEnvelope response, DateTimeOffset now)
    {
        GameWire.Validate(request, request.Source, request.Target, now);
        GameWire.Validate(response, request.Target, request.Source, now);
        if (Read(request, Target) != this || response.Kind != "population.result" ||
            response.CorrelationId != request.CorrelationId ||
            response.AssignmentRevision != Target.AssignmentRevision || response.Generation != Target.Generation ||
            response.Deadline > request.Deadline || response.MessageId == request.MessageId)
            throw new InvalidDataException("Unexpected Population response.");
        var result = GameWire.ReadPayload<Answer>(response);
        if (result.Target != Target || !result.View.Matches(Target.Service.Scope, Channel))
            throw new InvalidDataException("Invalid Population scope or counts.");
        return result.View;
    }
}
