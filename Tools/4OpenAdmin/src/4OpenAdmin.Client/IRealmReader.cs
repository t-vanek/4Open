using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Client;

public interface IRealmReader
{
    bool SupportsRealms { get; }
    // A selected instance already has a server-filtered view. Legacy sessions use the management scope.
    bool AllowsRealmGroup(byte group) => this is not IServiceManagement manager || manager.AllowsServiceGroup(group);
    Task<RealmDirectory> GetRealmAsync(byte group, CancellationToken token = default);
}
