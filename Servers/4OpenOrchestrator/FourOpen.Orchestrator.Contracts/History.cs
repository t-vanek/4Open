#nullable enable
using System;

namespace FourOpen.Orchestrator.Contracts.V2
{
    // Null ServiceId = all primary targets. 0 = environment. Otherwise include secondary targets.
    public sealed record ServiceHistoryQuery(Guid RequestId, DateTimeOffset FromUtc, DateTimeOffset UntilUtc,
        uint? ServiceId = null, string? Action = null, string[]? States = null,
        int Limit = 50, string? Continuation = null)
    {
        public bool IncludeReadinessIssues { get; init; }
    }

    public sealed record ServiceHistoryItem(Guid OperationId, DateTimeOffset AcceptedUtc, string Action,
        uint TargetId, string TargetName, uint MatchedServiceId, string MatchedServiceName,
        string State, string? ReasonCode)
    {
        public ServiceReadiness? Readiness { get; init; }
    }

    public sealed record ServiceHistoryPage(ServiceHistoryItem[] Items, string? Continuation);

    // In operation lookup mode require both OperatorId and OperationId.
    public sealed record AuditSearchQuery(Guid RequestId, DateTimeOffset FromUtc, DateTimeOffset UntilUtc,
        Guid? OperatorId = null, Guid? OperationId = null, string? Action = null,
        string? Outcome = null, int Limit = 50, string? Continuation = null);

    public sealed record AuditSearchItem(Guid EventId, DateTimeOffset OccurredUtc, Guid? OperatorId,
        string Action, string Outcome, Guid? RequestId, Guid? OperationId);

    public sealed record AuditSearchPage(AuditSearchItem[] Items, string? Continuation);
}
