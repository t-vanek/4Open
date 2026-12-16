using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace FourOpen.Orchestrator.Host;

// One observer per environment and service. Approvals come from the local administration CLI.
public sealed class AgentBinding
{
    public required string EnvironmentId { get; init; }
    public int ServiceId { get; init; }
    public Guid NodeId { get; set; }
    public string? Fingerprint { get; set; }
    public long Revision { get; set; }
    // A certificate change must not implicitly approve a replacement volume.
    public Guid? PinnedJournalId { get; set; }

    internal static void Configure(ModelBuilder model)
    {
        var row = model.Entity<AgentBinding>().ToTable("AgentBindings");
        row.HasKey(x => new { x.EnvironmentId, x.ServiceId });
        row.Property(x => x.EnvironmentId).HasMaxLength(64);
        row.Property(x => x.Fingerprint).HasMaxLength(64);
        row.Property(x => x.Revision).IsConcurrencyToken();
    }

    private sealed class Tables(DbContextOptions<Tables> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) => Configure(model);
    }

    internal static async Task Install(ControlDb db, bool sqlServer)
    {
        int count = sqlServer
            ? await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name = 'AgentBindings'").SingleAsync()
            : await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sqlite_master WHERE type='table' AND name='AgentBindings'").SingleAsync();
        if (count != 0)
        {
            if (sqlServer)
                await db.Database.ExecuteSqlRawAsync("""
                    IF COL_LENGTH('dbo.AgentBindings', 'PinnedJournalId') IS NULL
                        ALTER TABLE dbo.AgentBindings ADD PinnedJournalId uniqueidentifier NULL
                    """);
            else if (!await db.Database.SqlQueryRaw<int>(
                "SELECT 1 AS [Value] FROM pragma_table_info('AgentBindings') WHERE name='PinnedJournalId'").AnyAsync())
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE AgentBindings ADD PinnedJournalId TEXT NULL");
            return;
        }
        var options = new DbContextOptionsBuilder<Tables>();
        if (sqlServer) options.UseSqlServer(db.Database.GetDbConnection());
        else options.UseSqlite(db.Database.GetDbConnection());
        await using var additions = new Tables(options.Options);
        await additions.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
    }
}
