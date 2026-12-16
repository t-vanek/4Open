using System.Text.Json;
using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace FourOpen.Orchestrator.Host;

// Membership in a confirmed plan. Receipts and report steps remain authoritative for effects.
public sealed class HistoryEntry
{
    public Guid OperatorId { get; init; }
    public Guid OperationId { get; init; }
    public long ServiceId { get; init; }
    public long AcceptedTicks { get; init; }
    public required string Action { get; init; }
    public bool IsPrimary { get; init; }
    public long TargetId { get; init; }
    public required string TargetName { get; init; }
    public required string ServiceName { get; init; }

    public static HistoryEntry[] From(ServiceActionRecord record, ServiceActionPlan plan)
    {
        if (plan.PlanId != record.PlanId || plan.Targets == null ||
            plan.Action is not ("Start" or "Stop" or "Restart" or "Reconnect" or "RestartPolicy" or "AutoStart") ||
            (plan.ServiceId == 0) != (plan.Action == "AutoStart") ||
            plan.WholeGroup && plan.Action != "Stop")
            throw new InvalidDataException("Invalid service action plan.");

        HistoryEntry Entry(uint id, string name, string primary) => new()
        {
            OperatorId = record.OperatorId, OperationId = record.OperationId,
            AcceptedTicks = record.AcceptedUtc.UtcTicks, Action = plan.Action, IsPrimary = id == plan.ServiceId,
            ServiceId = id, ServiceName = name, TargetId = plan.ServiceId, TargetName = primary
        };

        if (plan.ServiceId == 0) return [Entry(0, "AutoStart", "AutoStart")];
        if (plan.Targets.Any(t => t == null || t.Name == null || t.ServiceId == 0))
            throw new InvalidDataException("Invalid member in service action plan.");
        var main = plan.Targets.FirstOrDefault(t => t.ServiceId == plan.ServiceId)
            ?? throw new InvalidDataException("Missing primary service.");
        if (!plan.WholeGroup) return [Entry(main.ServiceId, main.Name, main.Name)];
        return plan.Targets.DistinctBy(t => t.ServiceId).Select(t => Entry(t.ServiceId, t.Name, main.Name)).ToArray();
    }
}

internal static class HistorySchema
{
    internal static void Configure(ModelBuilder model)
    {
        var table = model.Entity<HistoryEntry>().ToTable("ServiceHistoryIndex");
        table.HasKey(h => new { h.OperatorId, h.OperationId, h.ServiceId });
        table.HasIndex(h => new { h.OperatorId, h.OperationId }).IsUnique().HasFilter("[IsPrimary] = 1");
        table.HasIndex(h => new { h.OperatorId, h.AcceptedTicks, h.OperationId }).HasFilter("[IsPrimary] = 1");
        table.HasIndex(h => new { h.OperatorId, h.ServiceId, h.AcceptedTicks, h.OperationId });
    }

    private sealed class Tables(DbContextOptions<Tables> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) => Configure(model);
    }

    internal static async Task Install(ControlDb db, bool sql)
    {
        var exists = sql
            ? await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name='ServiceHistoryIndex'").SingleAsync()
            : await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sqlite_master WHERE type='table' AND name='ServiceHistoryIndex'").SingleAsync();
        if (exists == 0)
        {
            var options = new DbContextOptionsBuilder<Tables>();
            if (sql) options.UseSqlServer(db.Database.GetDbConnection());
            else options.UseSqlite(db.Database.GetDbConnection());
            await using var additions = new Tables(options.Options);
            await additions.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }
        if (sql)
            await db.Database.ExecuteSqlRawAsync("""
                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.Audit') AND name = 'IX_Audit_OccurredUtc_Id')
                    CREATE INDEX IX_Audit_OccurredUtc_Id ON dbo.Audit(OccurredUtc, Id);
                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.Audit') AND name = 'IX_Audit_OperatorId_OperationId_OccurredUtc_Id')
                    CREATE INDEX IX_Audit_OperatorId_OperationId_OccurredUtc_Id ON dbo.Audit(OperatorId, OperationId, OccurredUtc, Id);
                """);
        else
            await db.Database.ExecuteSqlRawAsync("""
                CREATE INDEX IF NOT EXISTS IX_Audit_OccurredUtc_Id ON Audit(OccurredUtc, Id);
                CREATE INDEX IF NOT EXISTS IX_Audit_OperatorId_OperationId_OccurredUtc_Id ON Audit(OperatorId, OperationId, OccurredUtc, Id);
                """);

        // One transaction per batch. Recheck even after a downgrade or an interrupted upgrade.
        Guid? last = null;
        while (true)
        {
            var query = db.ServiceActionReports.AsNoTracking();
            if (last is Guid after) query = query.Where(r => r.PlanId.CompareTo(after) > 0);
            var batch = await query.OrderBy(r => r.PlanId).Take(100).ToArrayAsync();
            if (batch.Length == 0) return;
            var ids = batch.Select(r => r.OperationId).ToArray();
            var receipts = (await db.Receipts.AsNoTracking().Where(r => ids.Contains(r.OperationId))
                .Select(r => new { r.OperatorId, r.OperationId }).ToArrayAsync()).ToHashSet();
            var existing = (await db.ServiceHistoryIndex.AsNoTracking().Where(h => ids.Contains(h.OperationId))
                .ToArrayAsync()).ToLookup(h => (h.OperatorId, h.OperationId));
            foreach (var record in batch)
            {
                try
                {
                    if (!receipts.Contains(new { record.OperatorId, record.OperationId }))
                        throw new InvalidDataException("No receipt.");
                    var plan = JsonSerializer.Deserialize<ServiceActionPlan>(record.PlanJson)
                        ?? throw new InvalidDataException("Empty plan.");
                    var expected = HistoryEntry.From(record, plan).ToDictionary(h => h.ServiceId);
                    foreach (var row in existing[(record.OperatorId, record.OperationId)])
                        if (!expected.Remove(row.ServiceId, out var item) || item.IsPrimary != row.IsPrimary ||
                            item.TargetId != row.TargetId || item.AcceptedTicks != row.AcceptedTicks ||
                            item.Action != row.Action || item.ServiceName != row.ServiceName || item.TargetName != row.TargetName)
                            throw new InvalidDataException("Mismatched history entry.");
                    db.ServiceHistoryIndex.AddRange(expected.Values);
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException)
                {
                    throw new InvalidDataException($"Invalid service history for operator {record.OperatorId}, operation {record.OperationId}.", ex);
                }
            }
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            last = batch[^1].PlanId;
        }
    }
}
