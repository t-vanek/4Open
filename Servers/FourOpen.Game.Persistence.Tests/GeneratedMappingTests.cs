using FourOpen.Game.Persistence.Generated;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace FourOpen.Game.Persistence.Tests;

public class GeneratedMappingTests
{
    private static readonly Guid World = Guid.Parse("ea46ccc5-c1ae-4a2d-b50a-9c66d5dd732f");

    // Build provider metadata and SQL without opening a connection.
    private sealed class ModelOnlyContext : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseNpgsql();
        protected override void OnModelCreating(ModelBuilder model) => model.ApplyConfiguration(new LegacyCharacterMapping());
    }

    [Fact]
    public void SourceBitPatternsRoundTripThroughWiderPostgresTypes()
    {
        var row = LegacyCharacter.FromSource(World, 255, -1, 255, short.MinValue, int.MinValue, -1);
        row.Validate();
        Assert.Equal((World, (short)255, 4294967295L), (row.WorldId, row.GroupId, row.CharacterId));
        Assert.Equal(((short)255, 32768, 2147483648L, 4294967295L), (row.Level, row.MapId, row.Hp, row.Mp));
        Assert.Equal((-1, short.MinValue, int.MinValue, -1),
            (unchecked((int)row.CharacterId), unchecked((short)row.MapId), unchecked((int)row.Hp), unchecked((int)row.Mp)));
    }

    [Fact]
    public void RejectsUnknownIdentityButAllowsZeroVitalsAndMapZero()
    {
        Assert.Throws<InvalidDataException>(() => LegacyCharacter.FromSource(Guid.Empty, 1, 1, 1, 0, 0, 0));
        Assert.Throws<InvalidDataException>(() => LegacyCharacter.FromSource(World, 0, 1, 1, 0, 0, 0));
        Assert.Throws<InvalidDataException>(() => LegacyCharacter.FromSource(World, 1, 0, 1, 0, 0, 0));
        var row = LegacyCharacter.FromSource(World, 1, 1, 0, 0, 0, 0);
        Assert.Equal(((short)0, 0, 0L, 0L), (row.Level, row.MapId, row.Hp, row.Mp));
    }

    [Fact]
    public void ReapplyingTheSameValuesDoesNotAdvanceTheTargetRevision()
    {
        var row = LegacyCharacter.FromSource(World, 1, 42, 1, -1, -1, 0);
        row.ApplySource(1, -1, -1, 0);
        Assert.Equal(1L, row.Revision);
        row.ApplySource(2, 0, 0, -1);
        row.ApplySource(2, 0, 0, -1);
        Assert.Equal((World, (short)1, 42L, 2L), (row.WorldId, row.GroupId, row.CharacterId, row.Revision));
        Assert.Equal(((short)2, 0, 0L, 4294967295L), (row.Level, row.MapId, row.Hp, row.Mp));
    }

    [Fact]
    public void MappingKeepsIdenticalCharacterNumbersSeparateAcrossGroupsAndWorlds()
    {
        using var db = new ModelOnlyContext();
        var type = db.Model.FindEntityType(typeof(LegacyCharacter))!;
        Assert.Equal("game", type.GetSchema());
        Assert.Equal("legacy_character", type.GetTableName());
        var table = StoreObjectIdentifier.Table("legacy_character", "game");
        Assert.Equal(new[] { "world_id", "group_id", "character_id" },
            type.FindPrimaryKey()!.Properties.Select(p => p.GetColumnName(table)));
        Assert.Equal(nameof(LegacyCharacter.Revision), Assert.Single(type.GetProperties(), p => p.IsConcurrencyToken).Name);
        Assert.All(type.GetProperties(), p =>
        {
            Assert.False(p.IsNullable);
            Assert.Equal(ValueGenerated.Never, p.ValueGenerated);
        });
        db.AddRange(LegacyCharacter.FromSource(World, 1, 42, 1, 0, 0, 0),
            LegacyCharacter.FromSource(World, 2, 42, 1, 0, 0, 0),
            LegacyCharacter.FromSource(Guid.Parse("fd59159f-a427-479e-97fa-f0b069b52084"), 1, 42, 1, 0, 0, 0));
        Assert.Equal(3, db.ChangeTracker.Entries<LegacyCharacter>().Count());
        string script = db.Database.GenerateCreateScript();
        Assert.Contains("map_id BETWEEN 0 AND 65535", script);
        Assert.Contains("character_id BETWEEN 1 AND 4294967295", script);
        Assert.Contains("hp BETWEEN 0 AND 4294967295", script);
    }
}
