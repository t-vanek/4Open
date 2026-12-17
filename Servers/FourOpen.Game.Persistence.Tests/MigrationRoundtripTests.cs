using FourOpen.Game.Persistence.Generated;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace FourOpen.Game.Persistence.Tests;

public class MigrationRoundtripTests
{
    [PostgresFact]
    public async Task UnsignedSourceValuesSurviveReloadWhenWorldsAndGroupsReuseTheSameCharacterId()
    {
        await using var lab = await GameLab.CreateAsync();
        await using var other = await GameLab.CreateAsync();
        await using (var write = new GameDbContext(lab.Source))
        {
            write.AddRange(
                LegacyCharacter.FromSource(lab.World, 1, -1, 255, -1, int.MinValue, -1),
                LegacyCharacter.FromSource(lab.World, 255, -1, 0, 0, 0, 0),
                LegacyCharacter.FromSource(other.World, 1, -1, 1, short.MinValue, -1, int.MinValue));
            Assert.Equal(3, await write.SaveChangesAsync());
        }

        await using var reopened = GameLab.Reopen(lab.World);
        await using var read = new GameDbContext(reopened.Source);
        var rows = await read.Set<LegacyCharacter>().AsNoTracking()
            .Where(r => r.WorldId == lab.World || r.WorldId == other.World).ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row =>
        {
            row.Validate();
            Assert.Equal((4294967295L, 1L), (row.CharacterId, row.Revision));
        });
        var first = Assert.Single(rows, r => r.WorldId == lab.World && r.GroupId == 1);
        var second = Assert.Single(rows, r => r.WorldId == lab.World && r.GroupId == 255);
        var third = Assert.Single(rows, r => r.WorldId == other.World && r.GroupId == 1);
        Assert.Equal(((short)255, 65535, 2147483648L, 4294967295L), (first.Level, first.MapId, first.Hp, first.Mp));
        Assert.Equal(((short)0, 0, 0L, 0L), (second.Level, second.MapId, second.Hp, second.Mp));
        Assert.Equal(((short)1, 32768, 4294967295L, 2147483648L), (third.Level, third.MapId, third.Hp, third.Mp));
    }

    [PostgresFact]
    public async Task UnchangedInputDoesNotWriteAndAStaleContextCannotOverwriteANewerRevision()
    {
        await using var lab = await GameLab.CreateAsync();
        await using (var seed = new GameDbContext(lab.Source))
        {
            seed.Add(LegacyCharacter.FromSource(lab.World, 1, 42, 1, -1, -1, 0));
            Assert.Equal(1, await seed.SaveChangesAsync());
        }

        Task<LegacyCharacter> Load(GameDbContext db) => db.Set<LegacyCharacter>()
            .SingleAsync(r => r.WorldId == lab.World && r.GroupId == 1 && r.CharacterId == 42);
        await using var first = new GameDbContext(lab.Source);
        await using var second = new GameDbContext(lab.Source);
        var current = await Load(first);
        var stale = await Load(second);
        current.ApplySource(1, -1, -1, 0);
        Assert.Equal(1L, current.Revision);
        Assert.Equal(0, await first.SaveChangesAsync());

        current.ApplySource(2, 0, 123, 456);
        Assert.Equal(1, await first.SaveChangesAsync());
        stale.ApplySource(3, 5, 987, 654);
        var conflict = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        Assert.Same(stale, Assert.Single(conflict.Entries).Entity);

        await using var read = new GameDbContext(lab.Source);
        var saved = await Load(read);
        Assert.Equal(((short)2, 0, 123L, 456L, 2L), (saved.Level, saved.MapId, saved.Hp, saved.Mp, saved.Revision));
    }

    [PostgresFact]
    public async Task ApplicationRoleIsBoundByTheGeneratedConstraintsAndCannotCreateTables()
    {
        await using var lab = await GameLab.CreateAsync();
        Assert.Equal("four_open_lab", await lab.ReadAsync<string>("SELECT current_user::text"));
        Assert.False(await lab.ReadAsync<bool>("""
            SELECT has_database_privilege(current_database(), 'CREATE, TEMPORARY')
                OR has_schema_privilege('game', 'CREATE')
                OR has_table_privilege('game.legacy_character', 'TRUNCATE, REFERENCES, TRIGGER')
            """));
        var invalid = await Assert.ThrowsAsync<PostgresException>(() => lab.ExecuteAsync("""
            INSERT INTO game.legacy_character (world_id, group_id, character_id, level, map_id, hp, mp, revision)
            VALUES (@world, 1, 42, 1, 0, 4294967296, 0, 1)
            """));
        Assert.Equal(PostgresErrorCodes.CheckViolation, invalid.SqlState);
        Assert.Equal("ck_legacy_character_hp", invalid.ConstraintName);

        await using var connection = await lab.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var ddl = new NpgsqlCommand("CREATE TABLE game.forbidden_import_probe (id integer)", connection, transaction);
        var denied = await Assert.ThrowsAsync<PostgresException>(() => ddl.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        await transaction.RollbackAsync();
    }
}
