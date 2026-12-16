namespace FourOpen.Orchestrator.Contracts.V2;

public sealed record RealmQuery(Guid RequestId, byte Group);
public sealed record RealmChannel(byte Id, string Name, byte Status, ushort Full, ushort Busy, int Users);
public sealed record RealmMap(ushort Id, byte ServerId, byte Channel);
public enum DirectoryState { NotConfigured, Current, Unavailable }
public sealed record RealmDirectory(byte Group, string? Name, DateTimeOffset CapturedAt,
    DirectoryState ChannelState, RealmChannel[] Channels, DirectoryState MapState, RealmMap[] Maps);
