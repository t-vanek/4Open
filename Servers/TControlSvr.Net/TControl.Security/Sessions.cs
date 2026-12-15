using System.Security.Claims;
using System.Security.Cryptography;
using FourOpen.Control.Contracts.V2;
using OpenIddict.Abstractions;

namespace TControl.Host;

public sealed record Operator(Guid Id, int Role, Guid Stamp);

public sealed class Sessions(TimeProvider clock, AccessPolicy policy)
{
    private sealed record Entry(Guid Session, long Generation, byte[] Hash, string? Connection,
        ClaimsPrincipal Principal, DateTimeOffset Until);

    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly Lock _gate = new();

    public Reply<OpenedSession> Open(string connection, ClaimsPrincipal? user, OpenSessionRequest request, Snapshot state)
    {
        Reply<OpenedSession> Reject(string code) => new(request.RequestId, null, new(code));
        if (request.RequestId == Guid.Empty || request.PreviousSessionId == Guid.Empty ||
            (request.PreviousSessionId is null ? request.ResumeProof != null : request.ResumeProof?.Length != 32))
            return Reject("InvalidRequest");
        if (request.MajorVersion != 2) return Reject("UnsupportedVersion");
        if (Accounts.Validate(user) is not { } op || !policy.Can(op, AccessPolicy.Read)) return Reject("Forbidden");
        lock (_gate)
        {
            if (_entries.Values.Any(e => e.Connection == connection)) return Reject("AlreadyLoggedIn");
            _entries.TryGetValue(op.Id, out var old);
            // The hub checked the incoming stamp against SQL. A disconnected reservation
            // from before a reset must neither block a fresh login nor accept its old proof.
            if (old is { Connection: null } && (old.Until <= clock.GetUtcNow() ||
                Accounts.Validate(old.Principal, checkExpiration: false) != op))
            {
                _entries.Remove(op.Id);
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
            _entries[op.Id] = entry;
            return new(request.RequestId, new(entry.Session, entry.Generation, policy.Permissions(op), proof, state) { OperatorId = op.Id, SupportsServicePlans = true,
                SupportsServiceHistory = true, SupportsAuditSearch = true, SupportsSecurity = true, AllowedServiceGroups = policy.ServiceGroups(op) }, null);
        }
    }

    public HashSet<Guid> Online()
    {
        lock (_gate) return _entries.Where(e => e.Value.Connection != null).Select(e => e.Key).ToHashSet();
    }

    public Operator? Authorize(string connection)
    {
        lock (_gate)
        {
            var entry = _entries.Values.FirstOrDefault(e => e.Connection == connection);
            return entry == null ? null : Accounts.Validate(entry.Principal);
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
                    !enabled.Contains(op) || !policy.Can(op, AccessPolicy.Read))
                {
                    if (entry.Connection != null) ended.Add((entry.Connection, entry.Session));
                    _entries.Remove(id);
                }
            return _entries.Values.Select(e => e.Connection).OfType<string>().ToArray();
        }
    }
}
