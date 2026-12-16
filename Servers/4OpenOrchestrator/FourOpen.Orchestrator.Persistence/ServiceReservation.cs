using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace FourOpen.Orchestrator.Host;

// Positive keys identify services. The helper is shared by all Docker mutations.
// Several interrupted legacy operations may each need a separate environment hold.
public sealed class ServiceReservation
{
    public const long EnvironmentHold = 0;
    public const long DockerHelper = -1;
    public long ResourceId { get; init; }
    public Guid OperatorId { get; init; }
    public Guid OperationId { get; init; }
    public byte GroupId { get; init; }
    public bool WholeGroup { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        var row = model.Entity<ServiceReservation>().ToTable("ServiceReservations");
        row.HasKey(x => new { x.OperatorId, x.OperationId, x.ResourceId });
        row.HasIndex(x => x.ResourceId).IsUnique().HasFilter("[ResourceId] <> 0");
    }

    private sealed class Tables(DbContextOptions<Tables> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) => Configure(model);
    }

    internal static async Task Install(ControlDb db, bool sqlServer)
    {
        int count = sqlServer
            ? await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name = 'ServiceReservations'").SingleAsync()
            : await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sqlite_master WHERE type='table' AND name='ServiceReservations'").SingleAsync();
        if (count != 0) return;
        var options = new DbContextOptionsBuilder<Tables>();
        if (sqlServer) options.UseSqlServer(db.Database.GetDbConnection());
        else options.UseSqlite(db.Database.GetDbConnection());
        await using var additions = new Tables(options.Options);
        await additions.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
    }
}
