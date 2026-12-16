using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Client;

public interface IAgentDiagnostics
{
    bool SupportsAgentDiagnostics { get; }
    Task<AgentDiagnosticsPage> GetAgentDiagnosticsAsync(AgentDiagnosticsQuery query, CancellationToken token = default);
    Task<AgentProbeItem> RequestAgentProbeAsync(AgentProbeRequest request, CancellationToken token = default);
}
