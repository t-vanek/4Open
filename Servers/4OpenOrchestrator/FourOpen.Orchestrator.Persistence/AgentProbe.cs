using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace FourOpen.Orchestrator.Host;

public enum ProbeStatus { Queued, Issued, Observed, Unavailable, Unknown, Expired, Conflict, JournalChanged, BindingChanged }

// The local operator CLI submits one read-only diagnostic step per operation.
public sealed class AgentProbe
{
    public Guid OperationId { get; init; }
    public Guid StepId { get; init; }
    public required string EnvironmentId { get; init; }
    public Guid NodeId { get; init; }
    public long BindingRevision { get; init; }
    public long StartByUtcMs { get; init; }
    public Guid? JournalId { get; set; }
    public string? Digest { get; set; }
    public ProbeStatus Status { get; set; }
    public string? Observation { get; set; }
    public Guid? InstanceIdentity { get; set; }
    public long? FinishedUtcMs { get; set; }

    internal static void Configure(ModelBuilder model)
    {
        var row = model.Entity<AgentProbe>().ToTable("AgentProbes");
        row.HasKey(x => x.OperationId);
        row.HasIndex(x => x.StepId).IsUnique();
        row.Property(x => x.EnvironmentId).HasMaxLength(64);
        row.Property(x => x.Digest).HasMaxLength(64);
        row.Property(x => x.Observation).HasMaxLength(16);
        row.Property(x => x.Status).HasConversion<string>().HasMaxLength(24).IsConcurrencyToken();
        row.HasIndex(x => new { x.EnvironmentId, x.Status, x.StartByUtcMs });
        row.HasIndex(x => new { x.EnvironmentId, x.NodeId, x.BindingRevision, x.JournalId });
    }

    private sealed class Tables(DbContextOptions<Tables> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) => Configure(model);
    }

    internal static async Task Install(ControlDb db, bool sqlServer)
    {
        int count = sqlServer
            ? await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name = 'AgentProbes'").SingleAsync()
            : await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sqlite_master WHERE type='table' AND name='AgentProbes'").SingleAsync();
        if (count != 0) return;
        var options = new DbContextOptionsBuilder<Tables>();
        if (sqlServer) options.UseSqlServer(db.Database.GetDbConnection());
        else options.UseSqlite(db.Database.GetDbConnection());
        await using var additions = new Tables(options.Options);
        await additions.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
    }
}
