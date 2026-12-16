using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace FourOpen.Orchestrator.Host;

// NodeId is the durable installation ID. Keep the legacy CT route reserved even after revocation.
public sealed class RegisteredInstance
{
    public Guid NodeId { get; init; }
    public required string EnvironmentId { get; init; }
    public int PatchRoute { get; init; }
    public string Name { get; set; } = "";
    public long Revision { get; set; }
    public List<RegisteredService> Services { get; } = [];

    internal static void Configure(ModelBuilder model)
    {
        var instance = model.Entity<RegisteredInstance>().ToTable("AgentInstances");
        instance.HasKey(i => i.NodeId);
        instance.Property(i => i.NodeId).ValueGeneratedNever();
        instance.Property(i => i.Name).HasMaxLength(64);
        instance.Property(i => i.EnvironmentId).HasMaxLength(64);
        instance.Property(i => i.Revision).IsConcurrencyToken();
        instance.HasIndex(i => new { i.EnvironmentId, i.PatchRoute }).IsUnique();
        instance.HasMany(i => i.Services).WithOne().HasForeignKey(s => s.NodeId).OnDelete(DeleteBehavior.Restrict);

        var service = model.Entity<RegisteredService>().ToTable("AgentInstanceServices");
        service.HasKey(s => s.Id);
        service.Property(s => s.Id).ValueGeneratedNever();
        service.Property(s => s.Name).HasMaxLength(64);
        service.HasIndex(s => new { s.NodeId, s.Kind, s.Group, s.ServerId }).IsUnique();
    }

    private sealed class Tables(DbContextOptions<Tables> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) => Configure(model);
    }

    internal static async Task Install(ControlDb db, bool sqlServer)
    {
        var count = sqlServer
            ? await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name IN ('AgentInstances','AgentInstanceServices')").SingleAsync()
            : await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sqlite_master WHERE type='table' AND name IN ('AgentInstances','AgentInstanceServices')").SingleAsync();
        if (count == 2) return;
        if (count != 0) throw new InvalidOperationException("Incomplete instance registry. Restore both tables from backup.");
        var options = new DbContextOptionsBuilder<Tables>();
        if (sqlServer) options.UseSqlServer(db.Database.GetDbConnection());
        else options.UseSqlite(db.Database.GetDbConnection());
        await using var additions = new Tables(options.Options);
        await additions.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
    }
}

public sealed class RegisteredService
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid NodeId { get; init; }
    public InstanceServiceKind Kind { get; init; }
    public byte Group { get; init; }
    public byte ServerId { get; init; }
    public string Name { get; set; } = "";
    public Guid? WorldId { get; set; }
    public bool Active { get; set; }
}
