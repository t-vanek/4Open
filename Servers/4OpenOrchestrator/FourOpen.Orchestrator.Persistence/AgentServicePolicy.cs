using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace FourOpen.Orchestrator.Host;

// A standing start permission belongs to exactly one registered service and agent installation.
public sealed class AgentServicePolicy
{
    public Guid NodeId { get; init; }
    public Guid RegisteredId { get; init; }
    public Guid Version { get; set; }
    public bool Recovery { get; set; }
    public bool Maintenance { get; set; }
    public Guid OperatorId { get; set; }
    public Guid Stamp { get; set; }
    public int Role { get; set; }
    public Guid JournalId { get; set; }
    public long BindingRevision { get; set; }
    public long InventoryRevision { get; set; }
    public int Attempts { get; set; }
    public long LastAttemptMs { get; set; }
    public long RetryMs { get; set; }

    internal static void Configure(ModelBuilder model)
    {
        var row = model.Entity<AgentServicePolicy>().ToTable("AgentServicePolicies");
        row.HasKey(p => new { p.NodeId, p.RegisteredId });
        row.Property(p => p.Version).IsConcurrencyToken();
    }

    private sealed class Tables(DbContextOptions<Tables> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) => Configure(model);
    }

    internal static async Task Install(ControlDb db, bool sqlServer)
    {
        int count = sqlServer
            ? await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name = 'AgentServicePolicies'").SingleAsync()
            : await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sqlite_master WHERE type='table' AND name='AgentServicePolicies'").SingleAsync();
        if (count != 0) return;
        var options = new DbContextOptionsBuilder<Tables>();
        if (sqlServer) options.UseSqlServer(db.Database.GetDbConnection());
        else options.UseSqlite(db.Database.GetDbConnection());
        await using var additions = new Tables(options.Options);
        await additions.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
    }
}
