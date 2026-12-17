namespace FourOpen.Game;

public readonly record struct PlayerBinding(CharacterId Character, SessionId Session, EntityHandle Player, bool IsMain);

/// <summary>The player occurrence that owns a summon, companion or placed object.</summary>
public readonly record struct SummonOwner(CharacterId Character, EntityId Player);

/// <summary>A client delegated to steer a monster. It acquires no ownership of game state.</summary>
public readonly record struct AiController(CharacterId Character, SessionId Session);

/// <summary>
/// Pure rules over current bindings resolved by the map. Space comes from live placements,
/// never from coordinates or a channel supplied by the moving client.
/// </summary>
public static class MovementAuthority
{
    public static bool CanDriveSummon(in PlayerBinding sender, EntityHandle target, SummonOwner owner) =>
        target.Key.Kind is EntityKind.Summon or EntityKind.Companion or EntityKind.PlacedObject &&
        owner.Character == sender.Character && CanDriveInSpace(sender, target) && owner.Player == sender.Player.Id;

    public static bool CanDriveMonster(in PlayerBinding sender, EntityHandle target, AiController controller) =>
        target.Key.Kind == EntityKind.Monster &&
        controller.Character == sender.Character && controller.Session == sender.Session &&
        CanDriveInSpace(sender, target);

    private static bool CanDriveInSpace(in PlayerBinding sender, EntityHandle target) =>
        sender.IsMain && sender.Session != default && sender.Character != default &&
        sender.Player is not null && sender.Player.Key.Kind == EntityKind.Player && sender.Player.Key.Number == sender.Character.Value &&
        sender.Player.Id != default && sender.Player.Generation != 0 &&
        target.Id != default && target.Generation != 0 && target.Id != sender.Player.Id &&
        target.Key.Space == sender.Player.Key.Space;
}
