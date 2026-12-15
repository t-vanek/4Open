using FourOpen.Control.Contracts.V2;

namespace FourOpen.Admin.Client;

public interface IServiceManagement
{
    bool SupportsServicePlans { get; }
    Guid OperatorId { get; }
    Uri Server { get; }
    Task<ServiceActionPlan> PreviewServiceActionAsync(ServiceActionQuery query, CancellationToken token = default);
    Task<Operation> ExecuteServiceActionAsync(ConfirmServiceAction command, CancellationToken token = default);
    Task<Operation> GetOperationAsync(Guid operation, CancellationToken token = default);
    Task<ServiceActionReport> GetServiceActionReportAsync(Guid operation, CancellationToken token = default);
}
