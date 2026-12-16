using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace FourOpen.Orchestrator.Host;

public sealed class OperatorProfile
{
    public Guid Id { get; set; }
    public Guid Revision { get; set; }
    public string? Email { get; set; }
    public string? PendingEmail { get; set; }
    public string? MailHash { get; set; }
    public long MailUntil { get; set; }
    public long MailSent { get; set; }
    public int MailAttempts { get; set; }
    public Guid MailStamp { get; set; }
    public string? ResetHash { get; set; }
    public long ResetUntil { get; set; }
    public long ResetSent { get; set; }
    public int ResetAttempts { get; set; }
    public Guid ResetStamp { get; set; }
    public string? TicketHash { get; set; }
    public long TicketUntil { get; set; }
    public Guid TicketStamp { get; set; }
    public string? PendingFactor { get; set; }
    public string? PendingCodes { get; set; }
    public string? HelpHash { get; set; }
    public Guid HelpStamp { get; set; }
    public long HelpUntil { get; set; }
    public string? Backups { get; set; }
    public string? FactorFingerprint { get; set; }
    public long LastLogin { get; set; }
    public bool NeedsHelp { get; set; }
}

public sealed class LoginWindowState
{
    public required string Id { get; set; }
    public long Start { get; set; }
    public long Until { get; set; }
    public int Failures { get; set; }
    public int Strikes { get; set; }
    public long LastFailure { get; set; }
    public Guid Revision { get; set; }
    public string? Policy { get; set; }
}

internal sealed class OperatorTables(DbContextOptions<OperatorTables> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder model) => Configure(model);

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<LoginWindowState>().ToTable("LoginWindows").Property(w => w.Id).HasMaxLength(80);
        model.Entity<LoginWindowState>().Property(w => w.Revision).IsConcurrencyToken();
        model.Entity<OperatorProfile>().ToTable("OperatorProfiles").Property(p => p.Revision).IsConcurrencyToken();
    }

    internal static async Task Install(ControlDb db, bool sqlServer)
    {
        var count = sqlServer
            ? await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name IN ('LoginWindows','OperatorProfiles')").SingleAsync()
            : await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sqlite_master WHERE type='table' AND name IN ('LoginWindows','OperatorProfiles')").SingleAsync();
        if (count == 2) return;
        if (count != 0) throw new InvalidOperationException("Incomplete operator security schema.");
        var options = new DbContextOptionsBuilder<OperatorTables>();
        if (sqlServer) options.UseSqlServer(db.Database.GetDbConnection());
        else options.UseSqlite(db.Database.GetDbConnection());
        await using var additions = new OperatorTables(options.Options);
        await additions.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
    }
}
