using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using FourOpen.Game.Persistence.Generated;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FourOpen.Game.Persistence;

// This model owns progression and the import staging table. No tracked entities for
// balances, inventory, mail or receipts: each of those rows has a single SQL writer.
[Table("quest_runs", Schema = "game")]
internal sealed class QuestRun
{
    [Column("world_id")] public Guid WorldId { get; set; }
    [Column("run_id")] public Guid RunId { get; set; }
    [Column("character_id")] public long CharacterId { get; set; }
    [Column("quest_id")] public long QuestId { get; set; }
    [Column("version"), ConcurrencyCheck] public long Version { get; set; }
    [Column("eligible")] public bool Eligible { get; set; }
    [Column("completed")] public bool Completed { get; set; }
    [Column("reward_index")] public int RewardIndex { get; set; }
    [Column("reward_id")] public long RewardId { get; set; }
    [Column("quantity")] public int Quantity { get; set; }
}

internal sealed class GameDbContext(NpgsqlDataSource dataSource) : DbContext
{
    internal DbSet<QuestRun> Quests => Set<QuestRun>();
    internal GameActor? CheckedActor { get; set; }

    protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseNpgsql(dataSource);

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<QuestRun>().HasKey(q => new { q.WorldId, q.RunId });
        model.ApplyConfiguration(new LegacyCharacterMapping());
    }
}
