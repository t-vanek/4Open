namespace FourOpen.Orchestrator.Contracts.V2;

public sealed record FindItemsQuery(Guid RequestId, byte GroupId, ushort ItemId, string? Name);
public sealed record ItemMatch(ushort ItemId, byte InitialState, string Name);
public sealed record WorldItems(uint ServiceId, string Outcome, ItemMatch[] Items);
public sealed record ItemSearchResult(byte GroupId, WorldItems[] Worlds);

// Exactly one of GroupId and AllGroups must select a target. Zero never implies broadcast.
public sealed record PreviewAnnouncementQuery(Guid RequestId, byte? GroupId, bool AllGroups, string Text);
public sealed record AnnouncementTarget(byte GroupId, uint? ServiceId, string Kind);
public sealed record AnnouncementPreview(Guid PreviewId, DateTimeOffset ExpiresUtc,
    string Text, AnnouncementTarget[] Targets);
public sealed record SendAnnouncementCommand(Guid RequestId, Guid OperationId, Guid PreviewId);
public sealed record GameDelivery(AnnouncementTarget Target, string Outcome);
public sealed record GameOperation(Guid OperationId, string State, string? ReasonCode, GameDelivery[] Deliveries);
