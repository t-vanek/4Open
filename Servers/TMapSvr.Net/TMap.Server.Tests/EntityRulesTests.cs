using FourOpen.Game;
using Xunit;

namespace TMap.Server.Tests;

public class EntityRulesTests
{
    private static readonly EntityOwner Map = new();
    private static readonly EntitySpace Space = new(1, 0, 3, 5, "Europe", "Test");
    private static EntityKey Key(EntityKind kind) => new(Space, kind, 42);

    private static PlayerBinding Player() =>
        new(new CharacterId(42), SessionId.New(), new EntityLifetime().Activate(Key(EntityKind.Player), Map), true);

    [Fact]
    public void TransferAndReturnKeepTheOccurrenceButInvalidateBothEarlierPlacements()
    {
        var life = new EntityLifetime();
        var key = Key(EntityKind.Player);
        var original = life.Activate(key, Map);
        Assert.NotEqual(default, original.Id);
        Assert.Equal(original, life.Activate(key, Map));

        Assert.True(life.Suspend(Map));
        Assert.Null(life.Current);
        Assert.Equal(original.Id, life.Id);
        Assert.False(life.IsCurrent(original));

        var resumed = life.Activate(key, Map);
        Assert.Equal(original.Id, resumed.Id);
        Assert.True(resumed.Generation > original.Generation);
        Assert.False(life.IsCurrent(original));

        var transferred = life.Activate(key with { Space = Space with { Channel = 2 } }, Map);
        Assert.Equal(original.Id, transferred.Id);
        Assert.False(life.IsCurrent(resumed));
        var back = life.Activate(key, Map);
        Assert.True(life.IsCurrent(back));
        Assert.False(life.IsCurrent(transferred));
        Assert.False(life.IsCurrent(resumed));
        Assert.Equal(original.Id, back.Id);
    }

    [Fact]
    public void ReusingTheSameSlotAndObjectAfterEndCannotReviveAnOldCommand()
    {
        var life = new EntityLifetime();
        var old = life.Activate(Key(EntityKind.Monster), Map);
        Assert.True(life.End(Map));
        Assert.Null(life.Id);
        Assert.Null(life.Current);
        Assert.False(life.IsCurrent(old));

        var current = life.Activate(old.Key, Map);
        Assert.NotEqual(old.Id, current.Id);
        Assert.False(life.IsCurrent(old));
        Assert.False(life.IsCurrent(current with { Key = Key(EntityKind.Player) }));
        Assert.True(life.IsCurrent(current));
    }

    [Fact]
    public void ASecondOwnerCannotTakeAnActivePlacement()
    {
        var life = new EntityLifetime();
        var key = Key(EntityKind.Player);
        var original = life.Activate(key, Map);
        var other = new EntityOwner();
        Assert.Throws<InvalidOperationException>(() => life.Activate(key, other));
        Assert.Same(Map, life.Owner);
        Assert.True(life.IsCurrent(original));

        Assert.True(life.Suspend(Map));
        Assert.Null(life.Owner);
        var transferred = life.Activate(key, other);
        Assert.Same(other, life.Owner);
        Assert.Equal(original.Id, transferred.Id);
        Assert.False(life.IsCurrent(original));
        Assert.False(life.Suspend(Map));
        Assert.False(life.End(Map));
        Assert.True(life.Suspend(other));
        Assert.False(life.End(Map));
        Assert.True(life.End(other));
        Assert.Null(life.Owner);
    }

    [Fact]
    public void AnOccurrenceCannotChangeKindDuringTransfer()
    {
        var life = new EntityLifetime();
        var original = life.Activate(Key(EntityKind.Summon), Map);
        var changed = Key(EntityKind.Monster);
        Assert.Throws<InvalidOperationException>(() => life.Activate(changed, Map));
        Assert.True(life.IsCurrent(original));

        Assert.True(life.Suspend(Map));
        Assert.Throws<InvalidOperationException>(() => life.Activate(changed, Map));
        Assert.Null(life.Current);
        Assert.Null(life.Owner);
        Assert.Equal(original.Id, life.Id);
        Assert.True(life.End(Map));
        Assert.NotEqual(original.Id, life.Activate(changed, Map).Id);
    }

    [Theory]
    [InlineData((EntityKind)0)]
    [InlineData((EntityKind)255)]
    public void UnknownKindsLeaveTheValidPlacementIntact(EntityKind kind)
    {
        var life = new EntityLifetime();
        var active = life.Activate(Key(EntityKind.Summon), Map);
        Assert.Throws<ArgumentOutOfRangeException>(() => life.Activate(Key(kind), Map));
        Assert.True(life.IsCurrent(active));
    }

    [Theory]
    [InlineData(EntityKind.Player, false, false)]
    [InlineData(EntityKind.Monster, true, false)]
    [InlineData(EntityKind.Summon, false, true)]
    [InlineData(EntityKind.Companion, false, true)]
    [InlineData(EntityKind.PlacedObject, false, true)]
    [InlineData(EntityKind.Npc, false, false)]
    [InlineData(EntityKind.Switch, false, false)]
    [InlineData(EntityKind.Gate, false, false)]
    public void MovementUsesTheKindEvenWhenEveryNumberMatches(EntityKind kind, bool monster, bool summon)
    {
        var sender = Player();
        var target = new EntityLifetime().Activate(Key(kind), Map);
        var controller = new AiController(sender.Character, sender.Session);
        var owner = new SummonOwner(sender.Character, sender.Player.Id);

        Assert.Equal(monster, MovementAuthority.CanDriveMonster(sender, target, controller));
        Assert.Equal(summon, MovementAuthority.CanDriveSummon(sender, target, owner));
    }

    [Fact]
    public void AuthoritiesRequireTheCompleteSpace()
    {
        var sender = Player();
        var controller = new AiController(sender.Character, sender.Session);
        var owner = new SummonOwner(sender.Character, sender.Player.Id);
        foreach (var space in new[]
        {
            Space with { Channel = 2 }, Space with { MapId = 1 }, Space with { InstanceId = 4 },
            Space with { GroupId = 6 }, Space with { World = "Asia" }, Space with { Environment = "Other" }
        })
        {
            var monster = new EntityLifetime().Activate(Key(EntityKind.Monster) with { Space = space }, Map);
            var summon = new EntityLifetime().Activate(Key(EntityKind.Summon) with { Space = space }, Map);
            Assert.False(MovementAuthority.CanDriveMonster(sender, monster, controller));
            Assert.False(MovementAuthority.CanDriveSummon(sender, summon, owner));
        }
    }

    [Fact]
    public void ANewConnectionCannotInheritAiControlOrImpersonateAnEarlierOwner()
    {
        var sender = Player();
        var replacement = Player();
        var monster = new EntityLifetime().Activate(Key(EntityKind.Monster), Map);
        var summon = new EntityLifetime().Activate(Key(EntityKind.Summon), Map);
        var controller = new AiController(sender.Character, sender.Session);
        var owner = new SummonOwner(sender.Character, sender.Player.Id);

        Assert.Equal(sender.Character, replacement.Character);
        Assert.NotEqual(sender.Session, replacement.Session);
        Assert.False(MovementAuthority.CanDriveMonster(replacement, monster, controller));
        Assert.False(MovementAuthority.CanDriveSummon(replacement, summon, owner));

        var reconnected = sender with { Session = replacement.Session };
        Assert.False(MovementAuthority.CanDriveMonster(reconnected, monster, controller));
        Assert.True(MovementAuthority.CanDriveSummon(reconnected, summon, owner));
    }

    [Fact]
    public void InvalidBindingsFailClosedEvenWithMatchingIdentifiers()
    {
        var sender = Player();
        var monster = new EntityLifetime().Activate(Key(EntityKind.Monster), Map);
        var summon = new EntityLifetime().Activate(Key(EntityKind.Summon), Map);
        foreach (var invalid in new[]
        {
            sender with { IsMain = false },
            sender with { Character = new CharacterId(99) },
            sender with { Session = default },
            sender with { Player = sender.Player with { Id = default } },
            sender with { Player = sender.Player with { Generation = 0 } },
            sender with { Player = sender.Player with { Key = Key(EntityKind.Monster) } }
        })
        {
            var controller = new AiController(invalid.Character, invalid.Session);
            var owner = new SummonOwner(invalid.Character, invalid.Player.Id);
            Assert.False(MovementAuthority.CanDriveMonster(invalid, monster, controller));
            Assert.False(MovementAuthority.CanDriveSummon(invalid, summon, owner));
        }
    }
}
