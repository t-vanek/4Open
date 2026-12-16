using System.Text.Json;
using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Orchestrator.Core.Control;
using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class ReservationTests
{
    private readonly Guid _actor = Guid.NewGuid(), _operation = Guid.NewGuid();

    private static ServiceActionPlan Plan(uint id, byte group = 1, bool whole = false, bool docker = false)
    {
        ServiceActionTarget Member(uint service) => new(service, "node", group, 1, !docker, true, true, false,
            1, Guid.NewGuid(), Guid.NewGuid(), null, null) { Container = docker ? "world" : null };
        return ServiceSteps.Assign(new(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(30), id,
            "Stop", null, new(true, 1), whole, whole ? [Member(id), Member(id + 1)] : [Member(id)], 5));
    }

    [Fact]
    public void WholeGroupConflictsInBothDirectionsAndDockerSharesOneDriver()
    {
        var world = Plan(1, whole: true);
        var map = Plan(2);
        var other = Plan(3, 2);
        ServiceReservation[] Hold(ServiceActionPlan plan) => ServiceReservations.For(_actor, _operation, plan);
        Assert.Equal(new long[] { 1, 2 }, Hold(world).Select(r => r.ResourceId));
        Assert.True(ServiceReservations.Conflicts(map, Hold(world)));
        Assert.True(ServiceReservations.Conflicts(world, Hold(map)));
        Assert.True(ServiceReservations.Conflicts(Plan(5), Hold(world)));
        Assert.False(ServiceReservations.Conflicts(other, Hold(world)));
        Assert.False(ServiceReservations.Conflicts(Plan(5), Hold(map)));
        Assert.True(ServiceReservations.Conflicts(other with { ServiceId = 0, Action = "AutoStart" }, Hold(map)));
        var docker = Plan(9, 3, docker: true);
        Assert.True(ServiceReservations.Conflicts(Plan(10, 4, docker: true), Hold(docker)));
        Assert.False(ServiceReservations.Conflicts(other, Hold(docker)));
        Assert.False(ServiceReservations.Conflicts(Plan(10, 4, docker: true) with { Action = "Reconnect" }, Hold(docker)));
    }

    [Fact]
    public void StepIdsSurviveSerializationAndResultOrder()
    {
        var world = Plan(10, whole: true);
        var saved = JsonSerializer.Deserialize<ServiceActionPlan>(JsonSerializer.Serialize(world))!;
        Assert.True(ServiceSteps.Valid(saved));
        Assert.Equal(world.PlannedSteps, saved.PlannedSteps);
        var results = ServiceSteps.Identify(saved, [new(10, "Stop", true, null),
            new(11, "DisableRestart", true, false), new(10, "DisableRestart", true, true)]);
        Assert.Equal(world.PlannedSteps[2].StepId, results[1].StepId);
        Assert.False(ServiceSteps.Valid(saved with { PlannedSteps = [saved.PlannedSteps[0]] }));
        Assert.Throws<InvalidOperationException>(() => ServiceSteps.Identify(saved, [new(99, "Stop", true, null)]));
        Assert.Null(JsonSerializer.Deserialize<ServiceActionStep>("""{"ServiceId":1,"Effect":"Stop","Success":true}""")!.StepId);
    }

    private static async Task<ControlDb> Open()
    {
        var db = new ControlDb(new DbContextOptionsBuilder<ControlDb>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await Upgrade.Initialize(db);
        return db;
    }

    [Fact]
    public async Task UpgradeAndUniqueResourceRollBackTheEntireLosingTransaction()
    {
        await using var db = await Open();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE ServiceReservations");
        await Upgrade.Initialize(db);
        await Upgrade.Initialize(db);
        db.ServiceReservations.AddRange(ServiceReservations.For(_actor, _operation, Plan(2)));
        await db.SaveChangesAsync();
        var other = Guid.NewGuid();
        db.ServiceReservations.AddRange(ServiceReservations.For(other, _operation, Plan(1, whole: true)));
        db.Receipts.Add(new Receipt { OperatorId = other, OperationId = _operation, Command = "Stop/1", State = "Accepted" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        Assert.Equal(_actor, (await db.ServiceReservations.SingleAsync()).OperatorId);
        Assert.Empty(await db.Receipts.ToListAsync());
        Assert.Empty(await db.Audit.ToListAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecoveryRestoresGateBeforeFirstTickAndNeverRequeuesStartedJob(bool started)
    {
        await using var db = await Open();
        var plan = Plan(10, whole: true);
        var mailbox = new ControlMailbox();
        db.ServiceReservations.AddRange(ServiceReservations.For(_actor, _operation, plan));
        db.Receipts.Add(new Receipt { OperatorId = _actor, OperationId = _operation, State = "Accepted", Command = "Stop/10" });
        var job = new Dispatch { OperatorId = _actor, OperationId = _operation, ServiceId = 10, Action = "Stop", Started = started };
        db.Dispatches.Add(job);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await Commands.Recover(db, mailbox);
        await Commands.Recover(db, mailbox);
        Assert.True(mailbox.Reservations.Blocks(new() { Id = 11 }));
        Assert.True(mailbox.Reservations.Blocks(new() { Id = 12, Group = new() { GroupId = 1 } }));
        Assert.False(mailbox.Reservations.Blocks(new() { Id = 13, Group = new() { GroupId = 2 } }));
        var held = await db.ServiceReservations.ToListAsync();
        Assert.Equal(started ? "ReviewRequired" : "Busy", await Commands.Conflict(db, plan, held, default));
        Assert.Null(await Commands.Conflict(db, Plan(42, 2), held, default));
        Assert.True(ServiceReservations.Owns(job, plan, held));
        Assert.False(ServiceReservations.Owns(job, plan, [held[0]]));
        Assert.Equal(!started, await db.Dispatches.AnyAsync());
        Assert.Equal(started ? "Unknown" : "Accepted", (await db.Receipts.SingleAsync()).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ServiceReservations.ReleaseChecked(db, Guid.NewGuid(), _operation));
        if (!started)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => ServiceReservations.ReleaseChecked(db, _actor, _operation));
            return;
        }
        await ServiceReservations.ReleaseChecked(db, _actor, _operation);
        await Commands.Recover(db, mailbox);
        Assert.False(mailbox.Reservations.Blocks(new() { Id = 11 }));
        Assert.Equal("Unknown", (await db.Receipts.SingleAsync()).State);
        Assert.Single(await db.Audit.Where(a => a.Outcome == "OperatorChecked").ToListAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => ServiceReservations.ReleaseChecked(db, _actor, _operation));
    }
}
