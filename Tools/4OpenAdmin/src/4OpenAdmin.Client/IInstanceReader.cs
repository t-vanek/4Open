using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Client;

/// <summary>Reads only the installation bound to the current session.</summary>
public interface IInstanceReader
{
    bool SupportsInstance { get; }
    async Task<InstanceOverview> GetInstanceOverviewAsync(CancellationToken token = default) =>
        InstanceOverview.From(await GetInstanceAsync(token));
    Task<InstanceSnapshot> GetInstanceAsync(CancellationToken token = default);
}
