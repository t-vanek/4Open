using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Client;

public interface IInfrastructureReader
{
    bool SupportsInfrastructure { get; }
    Task<InfrastructureOverview> GetInfrastructureAsync(CancellationToken token = default);
}
