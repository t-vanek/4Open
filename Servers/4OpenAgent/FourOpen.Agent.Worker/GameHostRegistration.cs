using FourOpen.Communication;
using FourOpen.Communication.GameHost;

namespace FourOpen.Agent.Worker;

/// <summary>One authenticated Agent connection and assignment. The service supplies
/// a hello, never the container inventory against which it is checked.</summary>
internal sealed class GameHostRegistration
{
    private readonly AgentSession _session;
    private readonly PeerIdentity _controller;
    private readonly long _assignmentRevision;
    private readonly TimeProvider _clock;

    private static readonly TimeSpan HelloLifetime = TimeSpan.FromSeconds(10);
    private readonly Lock _gate = new();
    // Keep the high-water mark after a withdrawal or expiry. A new assignment or
    // Agent session starts a new bounded history and has its own hello correlation.
    private readonly Dictionary<string, Registration> _latest = new(StringComparer.Ordinal);

    private sealed record Registration(ServiceObservation Entry, long Received, long Sequence, Guid MessageId)
    {
        public bool Active { get; set; } = true;
    }

    internal GameHostRegistration(AgentSession session, PeerIdentity controller, long assignmentRevision, TimeProvider clock)
    {
        if (session == null || !Names.Valid(session.NodeId) || session.BootId == Guid.Empty ||
            session.SessionId == Guid.Empty || !GameWire.Valid(session.Agent) || session.Agent.Role != PeerRole.Agent ||
            !GameWire.Valid(controller) || controller.Role != PeerRole.Orchestrator ||
            controller.Scope != session.Agent.Scope || assignmentRevision <= 0 || clock == null)
            throw new InvalidDataException("Invalid Agent session or assignment.");

        _session = session;
        _controller = controller;
        _assignmentRevision = assignmentRevision;
        _clock = clock;
    }

    internal ServiceObservation Register(PeerIdentity authenticatedService, GameEnvelope frame, ServiceObservation observed)
    {
        GameWire.Validate(frame, authenticatedService, _session.Agent, _clock.GetUtcNow());
        if (frame.Kind != "service.hello" || frame.AssignmentRevision != _assignmentRevision ||
            frame.CorrelationId != _session.SessionId || frame.Sequence is not > 0 ||
            observed is not { Managed: true, Running: true, Generation: > 0 } ||
            observed.ServiceId != authenticatedService.Id || observed.ProcessId == Guid.Empty ||
            observed.Generation != frame.Generation || !GameDirectory.Digest(observed.Digest) ||
            observed.ContainerId is not { Length: 64 } || !observed.ContainerId.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Service hello does not match the current managed container.");

        var hello = GameWire.ReadPayload<ServiceHello>(frame);
        if (hello.Identity != authenticatedService || hello.ProcessId != observed.ProcessId ||
            hello.Generation != observed.Generation || !GameDirectory.ValidCapabilities(authenticatedService.Role, hello.Offered))
            throw new InvalidDataException("Unverified service identity, process or capability.");

        var registered = observed with { Hello = hello };
        lock (_gate)
        {
            GameWire.Validate(frame, authenticatedService, _session.Agent, _clock.GetUtcNow());
            long now = _clock.GetTimestamp();
            long sequence = frame.Sequence.Value;
            if (_latest.TryGetValue(observed.ServiceId, out var previous))
            {
                var prior = previous.Entry;
                bool sameGeneration = prior.Generation == observed.Generation;
                if (prior.Generation > observed.Generation || !sameGeneration && prior.ProcessId == observed.ProcessId ||
                    sameGeneration &&
                    (prior.ProcessId != observed.ProcessId || prior.ContainerId != observed.ContainerId ||
                     prior.Digest != observed.Digest || prior.Hello!.Identity != authenticatedService))
                    throw new InvalidDataException("Stale or conflicting service incarnation.");

                // A retransmission must not renew the lifetime of an old hello.
                if (previous.MessageId == frame.MessageId)
                {
                    if (!previous.Active || registered != prior || sequence != previous.Sequence ||
                        _clock.GetElapsedTime(previous.Received, now) >= HelloLifetime)
                        throw new InvalidDataException("Conflicting or expired service hello.");
                    return prior;
                }
                if (sameGeneration && sequence <= previous.Sequence)
                    throw new InvalidDataException("Out-of-order service hello.");
            }
            else if (_latest.Count >= GameDirectory.MaxServices)
                throw new InvalidDataException("Too many service identities in this Agent session.");

            _latest[observed.ServiceId] = new(registered, now, sequence, frame.MessageId);
            return registered;
        }
    }

    internal GameEnvelope Report(long sequence, bool snapshot, ServiceObservation[] entries, string[] removed)
    {
        if (sequence <= 0 || entries is not { Length: <= GameDirectory.MaxServices } ||
            removed is not { Length: <= GameDirectory.MaxServices } || snapshot && removed.Length != 0)
            throw new InvalidDataException("Invalid directory report.");

        // Freeze both arrays before checking them. Unregistered installations are visible
        // without capabilities, so the directory can still detect identity conflicts.
        var report = new DirectoryReport(_session.BootId, _session.SessionId, [.. entries], [.. removed]);
        if (report.Removed.Any(id => !Names.Valid(id)) || report.Observations.Any(entry =>
                entry == null || !Names.Valid(entry.ServiceId) || entry.ContainerId is not { Length: <= 64 } ||
                entry.Digest is not { Length: <= 64 }))
            throw new InvalidDataException("Invalid service inventory.");

        lock (_gate)
        {
            var utcNow = _clock.GetUtcNow();
            long now = _clock.GetTimestamp();
            var lifetime = HelloLifetime;
            foreach (var entry in report.Observations)
            {
                if (entry.Hello == null) continue;
                // An edited copy or an observation from a previous connection cannot
                // carry the proof of authentication of the current immutable record.
                if (!_latest.TryGetValue(entry.ServiceId, out var current) || !current.Active ||
                    !ReferenceEquals(entry, current.Entry))
                    throw new InvalidDataException("Unverified service hello.");
                var remaining = HelloLifetime - _clock.GetElapsedTime(current.Received, now);
                if (remaining <= TimeSpan.Zero) throw new InvalidDataException("Expired service hello.");
                if (remaining < lifetime) lifetime = remaining;
            }

            foreach (var id in report.Removed)
                if (_latest.TryGetValue(id, out var removedEntry)) removedEntry.Active = false;
            foreach (var entry in report.Observations)
                if (entry.Hello == null && _latest.TryGetValue(entry.ServiceId, out var stopped)) stopped.Active = false;
            if (snapshot)
                foreach (var (id, prior) in _latest)
                    if (!report.Observations.Any(e => e.ServiceId == id)) prior.Active = false;

            return new GameEnvelope(GameWire.Version, snapshot ? "directory.snapshot" : "directory.delta", 1,
                _session.Agent, _controller, Guid.NewGuid(), Guid.NewGuid(), utcNow + lifetime,
                _assignmentRevision, GameWire.WritePayload(report), Sequence: sequence);
        }
    }
}
