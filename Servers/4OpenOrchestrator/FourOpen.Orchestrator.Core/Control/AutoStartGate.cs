namespace FourOpen.Orchestrator.Core.Control;

// The command writer publishes a complete snapshot before revalidating in the mailbox.
// A tick already in progress must finish before that callback can run.
public sealed class AutoStartGate
{
    private sealed record Snapshot(bool All, HashSet<uint> Services, HashSet<byte> Groups);
    private volatile Snapshot _current = new(false, [], []);

    public void Publish(bool all, IEnumerable<uint> services, IEnumerable<byte> groups) =>
        _current = new(all, services.ToHashSet(), groups.ToHashSet());

    public bool Blocks(ServiceInstance service)
    {
        var snapshot = _current;
        return snapshot.All || snapshot.Services.Contains(service.Id) || snapshot.Groups.Contains(service.Group.GroupId);
    }
}
