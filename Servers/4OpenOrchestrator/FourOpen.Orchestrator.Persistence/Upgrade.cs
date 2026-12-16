using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace FourOpen.Orchestrator.Host;

/// <summary>Additive upgrades for the control database. Existing user, token and receipt data stay in place.</summary>
public static class Upgrade
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<Factor>().ToTable("Factors").HasKey(f => f.OperatorId);
        model.Entity<Factor>().Property(f => f.LastStep).IsConcurrencyToken();
        model.Entity<Dispatch>().ToTable("Dispatches").HasKey(d => new { d.OperatorId, d.OperationId });
        model.Entity<Dispatch>().Property(d => d.Started).IsConcurrencyToken();
        model.Entity<AuditEntry>().ToTable("Audit").HasIndex(a => a.OccurredUtc);
    }

    private sealed class AdditionalTables(DbContextOptions<AdditionalTables> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) => Configure(model);
    }

    internal static void ConfigureReports(ModelBuilder model)
    {
        model.Entity<GameReport>().ToTable("GameReports").HasKey(r => new { r.OperatorId, r.OperationId });
        model.Entity<GameReport>().HasIndex(r => new { r.OperatorId, r.PreviewId }).IsUnique();
    }

    private sealed class ReportTables(DbContextOptions<ReportTables> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) => ConfigureReports(model);
    }

    internal static void ConfigureActions(ModelBuilder model)
    {
        model.Entity<ServiceActionRecord>().ToTable("ServiceActionReports").HasKey(r => new { r.OperatorId, r.OperationId });
        model.Entity<ServiceActionRecord>().HasIndex(r => r.PlanId).IsUnique();
    }

    private sealed class ActionTables(DbContextOptions<ActionTables> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) => ConfigureActions(model);
    }

    public static async Task Initialize(ControlDb db)
    {
        if (await db.Database.EnsureCreatedAsync()) return;
        // Never install into an unrelated database.
        _ = await db.Settings.AnyAsync();
        _ = await db.Operators.AnyAsync();
        _ = await db.Receipts.AnyAsync();
        var sqlServer = db.Database.IsSqlServer();
        var count = sqlServer
            ? await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name IN ('Factors','Audit','Dispatches')").SingleAsync()
            : await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sqlite_master WHERE type='table' AND name IN ('Factors','Audit','Dispatches')").SingleAsync();
        if (count != 3) await InstallPreview2(db, sqlServer, count);
        int reports = sqlServer
            ? await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name = 'GameReports'").SingleAsync()
            : await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sqlite_master WHERE type='table' AND name='GameReports'").SingleAsync();
        if (reports == 0) await InstallReports(db, sqlServer);
        int actions = sqlServer
            ? await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name = 'ServiceActionReports'").SingleAsync()
            : await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sqlite_master WHERE type='table' AND name='ServiceActionReports'").SingleAsync();
        if (actions == 0) await InstallActions(db, sqlServer);
        await HistorySchema.Install(db, sqlServer);
        await OperatorTables.Install(db, sqlServer);
        await AgentBinding.Install(db, sqlServer);
        await AgentProbe.Install(db, sqlServer);
        await AgentOperation.Install(db, sqlServer);
        await AgentVerification.Install(db, sqlServer);
        await AgentServicePolicy.Install(db, sqlServer);
        await RegisteredInstance.Install(db, sqlServer);
        await ServiceReservation.Install(db, sqlServer);
    }

    private static async Task InstallActions(ControlDb db, bool sqlServer)
    {
        var options = new DbContextOptionsBuilder<ActionTables>();
        if (sqlServer) options.UseSqlServer(db.Database.GetDbConnection());
        else options.UseSqlite(db.Database.GetDbConnection());
        await using var additions = new ActionTables(options.Options);
        await additions.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
    }

    private static async Task InstallReports(ControlDb db, bool sqlServer)
    {
        var options = new DbContextOptionsBuilder<ReportTables>();
        if (sqlServer) options.UseSqlServer(db.Database.GetDbConnection());
        else options.UseSqlite(db.Database.GetDbConnection());
        await using var additions = new ReportTables(options.Options);
        await additions.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
    }

    private static async Task InstallPreview2(ControlDb db, bool sqlServer, int count)
    {
        if (count != 0) throw new InvalidOperationException("Incomplete control schema. Check the backup before upgrading.");
        var options = new DbContextOptionsBuilder<AdditionalTables>();
        var connection = db.Database.GetDbConnection();
        if (sqlServer) options.UseSqlServer(connection);
        else options.UseSqlite(connection);
        await using var additions = new AdditionalTables(options.Options);
        await additions.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
    }
}
