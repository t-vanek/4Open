using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host;

public sealed class ControlDb(DbContextOptions<ControlDb> options) : DbContext(options)
{
    public DbSet<ServiceReservation> ServiceReservations => Set<ServiceReservation>();
    public DbSet<RegisteredInstance> Instances => Set<RegisteredInstance>();
    public DbSet<AgentServicePolicy> AgentPolicies => Set<AgentServicePolicy>();
    public DbSet<AgentVerification> AgentVerifications => Set<AgentVerification>();
    public DbSet<AgentOperation> AgentOperations => Set<AgentOperation>();
    public DbSet<AgentProbe> AgentProbes => Set<AgentProbe>();
    public DbSet<AgentBinding> AgentBindings => Set<AgentBinding>();
    public DbSet<HistoryEntry> ServiceHistoryIndex => Set<HistoryEntry>();
    public DbSet<ServiceActionRecord> ServiceActionReports => Set<ServiceActionRecord>();
    public DbSet<GameReport> GameReports => Set<GameReport>();
    public DbSet<Factor> Factors => Set<Factor>();
    public DbSet<Dispatch> Dispatches => Set<Dispatch>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();
    public DbSet<Account> Operators => Set<Account>();
    public DbSet<Settings> Settings => Set<Settings>();
    public DbSet<Receipt> Receipts => Set<Receipt>();
    public DbSet<Notification> Outbox => Set<Notification>();

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken token = default)
    {
        foreach (var item in ChangeTracker.Entries<Receipt>().Where(e => e.State is EntityState.Added or EntityState.Modified).ToArray())
        {
            var r = item.Entity;
            Audit.Add(new(r.OperatorId, r.Command, r.Reason ?? r.State, operationId: r.OperationId));
        }
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, token);
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        base.OnModelCreating(model);
        AgentBinding.Configure(model);
        RegisteredInstance.Configure(model);
        AgentProbe.Configure(model);
        AgentOperation.Configure(model);
        AgentVerification.Configure(model);
        AgentServicePolicy.Configure(model);
        ServiceReservation.Configure(model);
        Upgrade.Configure(model);
        OperatorTables.Configure(model);
        Upgrade.ConfigureReports(model);
        Upgrade.ConfigureActions(model);
        HistorySchema.Configure(model);
        model.Entity<AuditEntry>().HasIndex(a => new { a.OccurredUtc, a.Id });
        model.Entity<AuditEntry>().HasIndex(a => new { a.OperatorId, a.OperationId, a.OccurredUtc, a.Id });
        model.Entity<Account>().Property(a => a.Stamp).IsConcurrencyToken();
        model.Entity<Account>().ToTable("Operators", table => table.HasCheckConstraint("CK_Operators_Role", "[Role] BETWEEN 1 AND 7"));
        model.Entity<Account>().Property(a => a.Login).HasMaxLength(50);
        model.Entity<Account>().HasIndex(a => a.Login).IsUnique();
        model.Entity<Settings>().Property(s => s.Id).ValueGeneratedNever();
        model.Entity<Settings>().Property(s => s.Revision).IsConcurrencyToken();
        model.Entity<Receipt>().HasKey(r => new { r.OperatorId, r.OperationId });
        model.Entity<Receipt>().Property(r => r.State).IsConcurrencyToken();
        model.Entity<Notification>().HasKey(n => n.Revision);
        model.Entity<Notification>().Property(n => n.Revision).ValueGeneratedNever();
    }
}

public sealed class Settings
{
    public int Id { get; set; } = 1;
    public bool Enabled { get; set; }
    public long Revision { get; set; }
    public AutoStartSetting Value() => new(Enabled, Revision);
}

// The receipt doubles as the command audit. It contains neither credentials nor connection proofs.
public sealed class Receipt
{
    public Guid OperatorId { get; set; }
    public Guid OperationId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public required string Command { get; set; }
    public required string State { get; set; }
    public string? Reason { get; set; }
    public long? Revision { get; set; }
    public bool? Enabled { get; set; }
    public Operation Result() => new(OperationId, State,
        Revision.HasValue ? new(Enabled!.Value, Revision.Value) : null, Reason);
}

public sealed class Notification
{
    public long Revision { get; set; }
    public bool Enabled { get; set; }
}

public sealed class Account
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Login { get; set; }
    public string PasswordHash { get; set; } = "";
    public int Role { get; set; }
    public bool Enabled { get; set; } = true;
    public Guid Stamp { get; set; } = Guid.NewGuid();
}

public sealed class GameReport
{
    public Guid OperatorId { get; set; }
    public Guid OperationId { get; set; }
    public Guid PreviewId { get; set; }
    public required string Deliveries { get; set; }
}

public sealed class ServiceActionRecord
{
    public Guid OperatorId { get; set; }
    public Guid OperationId { get; set; }
    public Guid PlanId { get; set; }
    public required string PlanJson { get; set; }
    public DateTimeOffset AcceptedUtc { get; set; }
    public DateTimeOffset ExecuteByUtc { get; set; }
    public DateTimeOffset? StartedUtc { get; set; }
    public string? StepsJson { get; set; }
}
