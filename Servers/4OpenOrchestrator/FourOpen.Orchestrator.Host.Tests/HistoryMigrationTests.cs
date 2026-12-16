using System.Text.Json;
using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class HistoryMigrationTests
{
    private static ServiceActionPlan GroupPlan()
    {
        var world = new ServiceActionTarget(9, "World", 1, 4, true, true, true, true, 1, Guid.NewGuid(), null, 0, null);
        var map = world with { ServiceId = uint.MaxValue, Name = "Map" };
        return new(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, 9, "Stop", null,
            new(false, 1), true, [map, world, map], 300);
    }

    private static ServiceActionRecord Seed(ControlDb db, Guid actor, Guid id, ServiceActionPlan plan)
    {
        db.Receipts.Add(new Receipt { OperatorId = actor, OperationId = id, Command = plan.Action, State = "Applied" });
        var report = new ServiceActionRecord
        {
            OperatorId = actor, OperationId = id, PlanId = plan.PlanId,
            PlanJson = JsonSerializer.Serialize(plan), AcceptedUtc = DateTimeOffset.UtcNow
        };
        db.ServiceActionReports.Add(report);
        return report;
    }

    [Fact]
    public async Task RebuildHandlesSeveralBatchesSameIdAcrossAccountsAndMissingMember()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ControlDb(new DbContextOptionsBuilder<ControlDb>().UseSqlite(connection).Options);
        await Upgrade.Initialize(db);
        var actor = Guid.NewGuid();
        var same = Guid.NewGuid();
        for (int i = 0; i < 101; ++i) Seed(db, actor, Guid.NewGuid(), GroupPlan());
        Seed(db, actor, same, GroupPlan());
        Seed(db, Guid.NewGuid(), same, GroupPlan() with { ServiceId = 0, Action = "AutoStart", WholeGroup = false });
        await db.SaveChangesAsync();
        await Upgrade.Initialize(db);
        Assert.Equal(205, await db.ServiceHistoryIndex.CountAsync());
        Assert.Equal(103, await db.ServiceHistoryIndex.CountAsync(x => x.IsPrimary));
        Assert.Single(await db.ServiceHistoryIndex.Where(x => x.ServiceId == 0).ToArrayAsync());
        await db.ServiceHistoryIndex.Where(x => !x.IsPrimary && x.OperationId == same).ExecuteDeleteAsync();
        await Upgrade.Initialize(db);
        Assert.Equal(205, await db.ServiceHistoryIndex.CountAsync());
        var member = await db.ServiceHistoryIndex.SingleAsync(x => !x.IsPrimary && x.OperationId == same);
        Assert.Equal("World", member.TargetName);
        Assert.Equal("Map", member.ServiceName);
        Assert.Equal(actor, member.OperatorId);
    }

    [Fact]
    public async Task InvalidPlanStopsBatchWithoutLosingReceipts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ControlDb(new DbContextOptionsBuilder<ControlDb>().UseSqlite(connection).Options);
        await Upgrade.Initialize(db);
        var id = Guid.NewGuid();
        Seed(db, Guid.NewGuid(), Guid.NewGuid(), GroupPlan());
        var damaged = Seed(db, Guid.NewGuid(), id, GroupPlan());
        damaged.PlanJson = "{";
        await db.SaveChangesAsync();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Upgrade.Initialize(db));
        Assert.Contains(id.ToString(), error.Message);
        Assert.Equal(2, await db.Receipts.CountAsync());
        Assert.False(await db.ServiceHistoryIndex.AnyAsync());
    }

    [Fact]
    public async Task ConflictRollsBackReceiptAndPlanAlongWithIndex()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ControlDb(new DbContextOptionsBuilder<ControlDb>().UseSqlite(connection).Options);
        await Upgrade.Initialize(db);
        var plan = GroupPlan();
        var record = Seed(db, Guid.NewGuid(), Guid.NewGuid(), plan);
        var rows = HistoryEntry.From(record, plan);
        db.ServiceHistoryIndex.AddRange(rows);
        db.ServiceHistoryIndex.Add(new HistoryEntry
        {
            OperatorId = record.OperatorId, OperationId = record.OperationId, Action = "Stop",
            ServiceId = 17, TargetId = 17, ServiceName = "duplicate", TargetName = "duplicate", IsPrimary = true
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.False(await db.Receipts.AnyAsync());
        Assert.False(await db.ServiceActionReports.AnyAsync());
        Assert.False(await db.ServiceHistoryIndex.AnyAsync());
        Assert.False(await db.Audit.AnyAsync());
    }
}
