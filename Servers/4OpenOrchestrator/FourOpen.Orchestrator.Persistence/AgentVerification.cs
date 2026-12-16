using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace FourOpen.Orchestrator.Host;

// Observations are stored separately from immutable commands and their dispatch reservations.
public sealed class AgentVerification
{
    public Guid OperationId { get; init; }
    public Guid NodeId { get; init; }
    public string Scope { get; init; } = "";
    public Guid? ResultIdentity { get; set; }
    public bool Pending { get; set; }
    public string? Evidence { get; set; }
    public FourOpen.Orchestrator.Contracts.V2.ServiceReadiness? Readiness { get; set; }

    internal static void Configure(ModelBuilder model)
    {
        var row = model.Entity<AgentVerification>().ToTable("AgentVerifications");
        row.HasKey(p => p.OperationId);
        row.HasIndex(p => new { p.NodeId, p.Pending });
        row.Property(p => p.Pending).IsConcurrencyToken();
    }

    private sealed class Tables(DbContextOptions<Tables> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) => Configure(model);
    }

    internal static async Task Install(ControlDb db, bool sqlServer)
    {
        int count = sqlServer
            ? await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name = 'AgentVerifications'").SingleAsync()
            : await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sqlite_master WHERE type='table' AND name='AgentVerifications'").SingleAsync();
        if (count != 0) return;
        var options = new DbContextOptionsBuilder<Tables>();
        if (sqlServer) options.UseSqlServer(db.Database.GetDbConnection());
        else options.UseSqlite(db.Database.GetDbConnection());
        await using var additions = new Tables(options.Options);
        await additions.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
    }
}
