using System.Security.Claims;
using System.Security.Cryptography;
using FourOpen.Orchestrator.Contracts.V2;
using OpenIddict.Abstractions;

namespace FourOpen.Orchestrator.Host;

public sealed record Operator(Guid Id, int Role, Guid Stamp);

public sealed class Sessions(TimeProvider clock, AccessPolicy policy)
{
    private sealed record Entry(Guid Session, long Generation, byte[] Hash, string? Connection,
        ClaimsPrincipal Principal, DateTimeOffset Until);

    private readonly record struct Key(Guid Operator, AgentTarget? Target);
    private readonly Dictionary<Key, Entry> _entries = [];
    private readonly Lock _gate = new();

    public Reply<OpenedSession> Open(string connection, ClaimsPrincipal? user, OpenSessionRequest request, Snapshot state, AgentChoice? selected = null, bool enableControl = false, bool enableAutomation = false)
    {
        Reply<OpenedSession> Reject(string code) => new(request.RequestId, null, new(code));
        if (request.RequestId == Guid.Empty || request.PreviousSessionId == Guid.Empty ||
            (request.PreviousSessionId is null ? request.ResumeProof != null : request.ResumeProof?.Length != 32))
            return Reject("InvalidRequest");
        if (request.MajorVersion != 2) return Reject("UnsupportedVersion");
        if (Accounts.Validate(user) is not { } op || !policy.Can(op, AccessPolicy.Read)) return Reject("Forbidden");
        if (request.Target != selected?.Target || selected != null && !policy.CanUseNode(op, selected.Target.NodeId))
            return Reject("Forbidden");
        var key = new Key(op.Id, selected?.Target);
        lock (_gate)
        {
            if (_entries.Values.Any(e => e.Connection == connection)) return Reject("AlreadyLoggedIn");
            _entries.TryGetValue(key, out var old);
            // The hub checked the incoming stamp against SQL. A disconnected reservation
            // from before a reset must neither block a fresh login nor accept its old proof.
            if (old is { Connection: null } && (old.Until <= clock.GetUtcNow() ||
                Accounts.Validate(old.Principal, checkExpiration: false) != op))
            {
                _entries.Remove(key);
                old = null;
            }
            if (old != null)
            {
                if (old.Connection != null || request.PreviousSessionId != old.Session ||
                    !CryptographicOperations.FixedTimeEquals(old.Hash, SHA256.HashData(request.ResumeProof!)))
                    return Reject("AlreadyLoggedIn");
            }
            else if (request.PreviousSessionId != null) return Reject("SessionExpired");
            var proof = RandomNumberGenerator.GetBytes(32);
            var entry = new Entry(old?.Session ?? Guid.NewGuid(), (old?.Generation ?? 0) + 1,
                SHA256.HashData(proof), connection, user!, DateTimeOffset.MaxValue);
            _entries[key] = entry;
            if (selected != null)
            {
                bool control = enableControl && (!enableAutomation || request.SupportsAgentAutomation) &&
                    request.SupportsAgentControl && policy.Can(op, AccessPolicy.AgentControl)
                    && policy.Can(op, AccessPolicy.Operations);
                var grants = policy.Permissions(op).Where(p => p is AccessPolicy.Read or AccessPolicy.AgentRead or AccessPolicy.AgentProbe ||
                    control && enableAutomation && p == AccessPolicy.AgentAutomation ||
                    control && p is AccessPolicy.Operations or AccessPolicy.AgentControl or AccessPolicy.Start or AccessPolicy.Stop);
                return new(request.RequestId, new(entry.Session, entry.Generation, grants.ToArray(), proof, state)
                {
                    OperatorId = op.Id, SelectedAgent = selected, SupportsAgentDiagnostics = true, SupportsServicePlans = control, SupportsServiceHistory = control,
                    AllowedServiceGroups = control ? policy.ServiceGroups(op) : [0]
                }, null);
            }
            return new(request.RequestId, new(entry.Session, entry.Generation, policy.Permissions(op), proof, state) { OperatorId = op.Id, SupportsServicePlans = true,
                SupportsServiceHistory = true, SupportsAuditSearch = true, SupportsSecurity = true, AllowedServiceGroups = policy.ServiceGroups(op) }, null);
        }
    }

    public HashSet<Guid> Online()
    {
        lock (_gate) return _entries.Where(e => e.Value.Connection != null).Select(e => e.Key.Operator).ToHashSet();
    }

    public AgentTarget? Target(string connection)
    {
        lock (_gate) return _entries.FirstOrDefault(e => e.Value.Connection == connection).Key.Target;
    }

    public Operator? Authorize(string connection)
    {
        lock (_gate)
        {
            var (key, entry) = _entries.FirstOrDefault(e => e.Value.Connection == connection);
            if (entry == null || Accounts.Validate(entry.Principal) is not { } op) return null;
            return key.Target == null || policy.CanUseNode(op, key.Target.NodeId) ? op : null;
        }
    }

    public Guid? Disconnect(string connection, bool release)
    {
        lock (_gate)
        {
            var (id, current) = _entries.FirstOrDefault(e => e.Value.Connection == connection);
            if (current == null) return null;
            if (release) _entries.Remove(id);
            else _entries[id] = current with { Connection = null, Until = clock.GetUtcNow().AddSeconds(30) };
            return current.Session;
        }
    }

    public string[] Recipients(HashSet<Operator> enabled, out List<(string Connection, Guid Session)> ended)
    {
        lock (_gate)
        {
            ended = [];
            foreach (var (id, entry) in _entries.ToArray())
                if (entry.Until <= clock.GetUtcNow() ||
                    Accounts.Validate(entry.Principal, checkExpiration: entry.Connection != null) is not { } op ||
                    !enabled.Contains(op) || !policy.Can(op, AccessPolicy.Read) ||
                    id.Target != null && !policy.CanUseNode(op, id.Target.NodeId))
                {
                    if (entry.Connection != null) ended.Add((entry.Connection, entry.Session));
                    _entries.Remove(id);
                }
            return _entries.Values.Select(e => e.Connection).OfType<string>().ToArray();
        }
    }
}
