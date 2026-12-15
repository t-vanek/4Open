using System.Collections.Concurrent;

namespace FourOpen.Admin.Client;

// Control closes both sockets on a duplicate operator login. Reserve before
// creating the transport and release only after the previous one has closed.
internal sealed class OperatorSessions
{
    private readonly ConcurrentDictionary<(string Host, int Port, string User), byte> _active = new();

    internal Action Reserve(ControlEndpoint endpoint, string user)
    {
        var key = (endpoint.Host.ToUpperInvariant(), endpoint.Port, user.ToUpperInvariant());
        if (!_active.TryAdd(key, 0))
            throw new InvalidOperationException("An operator session is already opening or active.");
        return () => _active.TryRemove(key, out _);
    }
}
