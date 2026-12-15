using System.Collections.Immutable;

namespace FourOpen.Admin.Client;

/// <summary>An immutable request. Only queries may share a response.</summary>
public interface IRequest;
/// <summary>Each query declares the specific reply type used to match it.</summary>
public interface IRequest<TResponse> : IRequest where TResponse : IAdminMessage;
public interface IAdminMessage;

public interface IRequestDispatcher
{
    /// <summary>Queries can share a reply. Writes can be cancelled only while queued.</summary>
    Task<TResponse> SendAsync<TResponse>(IRequest<TResponse> request,
        CancellationToken cancellationToken = default) where TResponse : IAdminMessage;
}

/// <summary>A write. Each call is ordered independently and is never replayed.</summary>
public sealed record SetAutoStartRequest(bool Enabled) : IRequest<AutoStartResult>;
public enum WriteOutcome { Unknown, Observed }
public sealed record AutoStartResult(WriteOutcome Outcome) : IAdminMessage;

public sealed record GetServicesRequest : IRequest<ServiceListResponse>;
public sealed record ServiceListResponse(ClusterSnapshot Snapshot) : IAdminMessage;

public sealed record GetPreVersionsRequest : IRequest<PreVersionListResponse>;
public sealed record PreVersionFile(uint BetaVersion, string Path, string Name, uint Size);
public sealed record PreVersionListResponse(ImmutableArray<PreVersionFile> Files) : IAdminMessage;

/// <summary>Control does not identify the rejected request.</summary>
public sealed record RequestDenied : IAdminMessage;
