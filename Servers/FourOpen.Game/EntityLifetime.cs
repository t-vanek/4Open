namespace FourOpen.Game;

/// <summary>One occurrence, independent of the number reused by the client protocol.</summary>
public readonly record struct EntityId(Guid Value);

public readonly record struct CharacterId(uint Value);

public readonly record struct SessionId(Guid Value)
{
    public static SessionId New() => new(Guid.NewGuid());
}

// Internal kinds. The protocol adapter maps wire type codes to these values.
public enum EntityKind : byte
{
    Player = 1,
    Monster,
    Summon,
    Companion,
    PlacedObject,
    Npc,
    Gate,
    Switch
}

/// <summary>The existing single-world adapter knows the group, channel and map.</summary>
public readonly record struct EntitySpace(byte Channel, ushort MapId, uint InstanceId = 0,
    ushort GroupId = 0, string? World = null, string? Environment = null);

public readonly record struct EntityKey(EntitySpace Space, EntityKind Kind, uint Number);

/// <summary>Immutable target shared by the object and all queued commands. Generation changes
/// on placement. Moving inside a space reuses this handle.</summary>
public sealed record EntityHandle(EntityId Id, EntityKey Key, ulong Generation);

/// <summary>One host's local ownership marker. Its reference identity is valid only in this process.</summary>
public sealed class EntityOwner { }

/// <summary>
/// Held by one game object, updated only by its map. The map's own indexes decide which
/// object occupies a key. This component stores no second copy of position or vitals.
/// </summary>
public sealed class EntityLifetime
{
    private EntityHandle? _last;
    private EntityOwner? _lastOwner;
    private bool _active;

    public EntityOwner? Owner => _active ? _lastOwner : null;
    public EntityHandle? Current => Owner is null ? null : _last;
    public EntityId? Id => _last?.Id;

    public EntityHandle Activate(EntityKey key, EntityOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (Owner is not null && !ReferenceEquals(Owner, owner))
            throw new InvalidOperationException("Suspend the occurrence before changing its owner.");
        if (_active && _last?.Key == key) return _last;
        if (!Enum.IsDefined(key.Kind)) throw new ArgumentOutOfRangeException(nameof(key));
        if (_last is not null && _last.Key.Kind != key.Kind)
            throw new InvalidOperationException("End the occurrence before changing its kind.");

        var id = Id ?? new EntityId(Guid.NewGuid());
        _last = new EntityHandle(id, key, checked((_last?.Generation ?? 0) + 1));
        _lastOwner = owner;
        _active = true;
        return _last;
    }

    public bool IsCurrent(EntityHandle handle) => Owner is not null && _last == handle;

    /// <summary>A temporary departure invalidates commands even on return to the same space.</summary>
    public bool Suspend(EntityOwner owner)
    {
        if (!_active || _lastOwner != owner) return false;
        _active = false;
        return true;
    }

    /// <summary>Only the most recent owner may end a suspended occurrence, including an aborted transfer.</summary>
    public bool End(EntityOwner owner)
    {
        if (_lastOwner is null || _lastOwner != owner) return false;
        _active = false;
        _lastOwner = null;
        _last = null;
        return true;
    }
}
