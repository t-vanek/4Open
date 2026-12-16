using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Client;

public interface IServiceManagement
{
    bool SupportsServicePlans { get; }
    AgentTarget? ControlTarget => null;
    IReadOnlyList<byte>? AllowedServiceGroups => null;
    bool AllowsServiceGroup(byte? group) =>
        AllowedServiceGroups is not { } allowed || group.HasValue && allowed.Contains(group.Value);
    Guid OperatorId { get; }
    Uri Server { get; }
    Task<ServiceActionPlan> PreviewServiceActionAsync(ServiceActionQuery query, CancellationToken token = default);
    Task<Operation> ExecuteServiceActionAsync(ConfirmServiceAction command, CancellationToken token = default);
    Task<Operation> GetOperationAsync(Guid operation, CancellationToken token = default);
    Task<ServiceActionReport> GetServiceActionReportAsync(Guid operation, CancellationToken token = default);
}
