using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace FourOpen.Orchestrator.Host;

// A process operation is never picked up by the local service dispatcher.
// ActiveNode stays reserved until the outcome is known or an administrator reconciles it.
public sealed class AgentOperation
{
    public Guid OperationId { get; init; }
    public Guid OperatorId { get; init; }
    public Guid Stamp { get; init; }
    public int Role { get; init; }
    public Guid NodeId { get; init; }
    public string EnvironmentId { get; init; } = "";
    public long PatchId { get; init; }
    public byte GroupId { get; init; }
    public string Action { get; init; } = "";
    public List<AgentOperationTarget> Targets { get; init; } = [];
    public Guid? ActiveNode { get; set; }
    public Guid PlanId { get; init; }
    public Guid AgentSession { get; init; }
    public string Plan { get; init; } = "";
    public string Step { get; init; } = "";
    public string State { get; set; } = OperationStates.Accepted;
    public string? Reason { get; set; }
    public long AcceptedMs { get; init; }
    public long? IssuedMs { get; set; }
    public long? FinishedMs { get; set; }

    internal static void Configure(ModelBuilder model)
    {
        var row = model.Entity<AgentOperation>().ToTable("AgentOperations");
        row.HasKey(x => x.OperationId);
        row.Property(x => x.EnvironmentId).HasMaxLength(128);
        row.Property(x => x.Action).HasMaxLength(16);
        row.HasIndex(x => new { x.NodeId, x.OperatorId, x.AcceptedMs, x.OperationId });
        row.HasMany(x => x.Targets).WithOne().HasForeignKey(x => x.OperationId);
        model.Entity<AgentOperationTarget>().ToTable("AgentOperationTargets")
            .HasKey(x => new { x.OperationId, x.ServiceId });
        row.HasIndex(x => x.PlanId).IsUnique();
        row.HasIndex(x => x.ActiveNode).IsUnique().HasFilter("[ActiveNode] IS NOT NULL");
        row.Property(x => x.ActiveNode).IsConcurrencyToken();
        row.Property(x => x.IssuedMs).IsConcurrencyToken();
        row.Property(x => x.State).HasMaxLength(24).IsConcurrencyToken();
        row.Property(x => x.Reason).HasMaxLength(64);
    }

    private sealed class Tables(DbContextOptions<Tables> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) => Configure(model);
    }

    internal static async Task Install(ControlDb db, bool sqlServer)
    {
        int count = sqlServer
            ? await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name = 'AgentOperations'").SingleAsync()
            : await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sqlite_master WHERE type='table' AND name='AgentOperations'").SingleAsync();
        if (count != 0) return;
        var options = new DbContextOptionsBuilder<Tables>();
        if (sqlServer) options.UseSqlServer(db.Database.GetDbConnection());
        else options.UseSqlite(db.Database.GetDbConnection());
        await using var additions = new Tables(options.Options);
        await additions.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
    }
}

public sealed class AgentOperationTarget
{
    public Guid OperationId { get; init; }
    public long ServiceId { get; init; }
}
