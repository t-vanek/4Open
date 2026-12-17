using FourOpen.Game;

namespace TMap.Server.Map;

public sealed partial class MapState
{
    // One writer per MapState. The existing dictionaries are the only live object indexes.
    internal EntityOwner Owner { get; } = new();
    private readonly Func<uint, SessionId> _hostSession;
    private readonly byte _groupId;

    public MapState(byte groupId = 1)
    {
        _groupId = groupId;
        _hostSession = id => FindByChar(id)?.SessionId ?? default;
    }

    private EntitySpace Space(byte channel, ushort mapId) => new(channel, mapId, GroupId: _groupId);

    // The original objects expose mutable channel/map fields. During a transition these may
    // already name the destination while the cell and occurrence still belong to the source.
    private EntityHandle? Placement(EntityLifetime entity, byte channel, ushort mapId) =>
        entity.Owner == Owner && entity.Current is { } handle &&
        handle.Key.Space.Channel == channel && handle.Key.Space.MapId == mapId ? handle : null;

    internal Monster? ResolveMonster(EntityHandle handle) =>
        FindMonster(handle.Key.Number) is { } m && Placement(m.Entity, m.Channel, m.MapId) == handle ? m : null;

    internal EntityHandle? PlacedPlayer(uint number) =>
        FindByChar(number) is { Char: { } ch } s && ch.CharId == number
            ? Placement(s.Entity, s.Channel, ch.MapId) : null;

    internal EntityHandle? PlacedRecall(byte type, uint number) =>
        FindRecall(type, number) is { InMap: true } m ? Placement(m.Entity, m.Channel, m.MapId) : null;

    /// <summary>Validate a queued command against the current occurrence and placement.</summary>
    internal bool IsCurrent(EntityHandle handle)
    {
        var (space, kind, number) = handle.Key;
        var placement = kind switch
        {
            EntityKind.Player => PlacedPlayer(number),
            EntityKind.Monster when FindMonster(number) is { } m => Placement(m.Entity, m.Channel, m.MapId),
            EntityKind.Summon => PlacedRecall(RecallMon.OtRecall, number),
            EntityKind.Companion => PlacedRecall(RecallMon.OtCompanion, number),
            EntityKind.PlacedObject => PlacedRecall(RecallMon.OtSelf, number),
            EntityKind.Npc when number <= ushort.MaxValue => FindNpc((ushort)number)?.Entity.Current,
            EntityKind.Gate => FindGate(space.Channel, space.MapId, number)?.Entity.Current,
            EntityKind.Switch => FindSwitch(space.Channel, space.MapId, number)?.Entity.Current,
            _ => null
        };
        return placement == handle;
    }

    internal bool IsActiveMain(ClientSession s) =>
        s.IsMain && !s.TeleportPending && s.State == EnterState.InGame &&
        s.Char is { } ch && ch.CharId == s.CharId && s.Grid is { } grid &&
        grid.Channel == s.Channel && grid.MapId == ch.MapId &&
        s.Entity.Owner == Owner && ReferenceEquals(FindByChar(s.CharId), s);

    // A movement packet is processed synchronously on the map thread. Resolve the sender
    // once per batch and resolve each of its targets just before applying that step.
    internal bool TryGetDriver(ClientSession s, out PlayerBinding driver)
    {
        if (IsActiveMain(s) && s.Entity.Current is { } player)
        {
            driver = new PlayerBinding(new CharacterId(s.CharId), s.SessionId, player, s.IsMain);
            return true;
        }
        driver = default;
        return false;
    }

    internal bool CanDriveMonster(ClientSession s, Monster m) =>
        TryGetDriver(s, out var driver) && ReferenceEquals(DrivenMonster(driver, m.Id), m);

    internal Monster? DrivenMonster(in PlayerBinding driver, uint number) =>
        FindMonster(number) is { } m && Placement(m.Entity, m.Channel, m.MapId) is { } target &&
        MovementAuthority.CanDriveMonster(driver, target, m.Controller) ? m : null;

    internal ClientSession? ControllerOf(Monster m) =>
        m.HostId != 0 && FindByChar(m.HostId) is { } s && CanDriveMonster(s, m) ? s : null;

    internal bool CanDriveSummon(ClientSession s, RecallMon m) =>
        TryGetDriver(s, out var driver) && ReferenceEquals(DrivenSummon(s, driver, m.ObjType, m.Id), m);

    internal RecallMon? DrivenSummon(ClientSession s, in PlayerBinding driver, byte type, uint number)
    {
        if (FindRecall(type, number) is not { InMap: true } m || Placement(m.Entity, m.Channel, m.MapId) is not { } target)
            return null;
        IReadOnlyDictionary<uint, RecallMon>? owned = m.ObjType switch
        {
            RecallMon.OtRecall => s.Char!.Recalls,
            RecallMon.OtCompanion => s.Char!.CompanionObjs,
            RecallMon.OtSelf => s.Char!.SelfObjs,
            _ => null
        };
        return owned is not null && ReferenceEquals(owned.GetValueOrDefault(m.Id), m) &&
            MovementAuthority.CanDriveSummon(driver, target, m.Owner) ? m : null;
    }
}
