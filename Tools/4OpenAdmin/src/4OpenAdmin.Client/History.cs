namespace FourOpen.Admin.Client
{
    using FourOpen.Orchestrator.Contracts.V2;

    public interface IServiceHistory
    {
        bool SupportsServiceHistory { get; }
        Task<ServiceHistoryPage> ListMyServiceActionsAsync(ServiceHistoryQuery query,
            CancellationToken token = default);
    }

    public interface IAuditReader
    {
        bool SupportsAuditSearch { get; }
        Task<AuditPage> GetAuditAsync(int limit = 25, CancellationToken token = default);
        Task<AuditSearchPage> SearchAuditAsync(AuditSearchQuery query,
            CancellationToken token = default);
    }
}
