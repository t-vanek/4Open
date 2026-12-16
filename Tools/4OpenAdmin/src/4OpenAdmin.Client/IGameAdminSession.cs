using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Client;

/// <summary>One personal session shared by the monitoring view and game operations.</summary>
public interface IGameAdminSession : IAsyncDisposable
{
    Task<SessionEnd> Completion { get; }
    ClusterSnapshot? LiveSnapshot { get; }
    Snapshot State { get; }
    long Generation { get; }
    IReadOnlyList<string> Permissions { get; }
    Task<ItemSearchResult> FindItemsAsync(FindItemsQuery request, CancellationToken token = default);
    Task<AnnouncementPreview> PreviewAnnouncementAsync(PreviewAnnouncementQuery request, CancellationToken token = default);
    Task<GameOperation> SendAnnouncementAsync(SendAnnouncementCommand request, CancellationToken token = default);
    Task<GameOperation> GetGameOperationAsync(Guid operation, CancellationToken token = default);
}
