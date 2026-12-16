using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Agent.Contracts;
using FourOpen.Agent.Worker;
using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class AgentProbeTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("probe-");
    private readonly AgentOptions _options = new() { EnvironmentId = "lab", NodeId = Guid.NewGuid(), NodeName = "P01" };
    private readonly AgentSession _session = new(Guid.NewGuid(), Guid.NewGuid(), 1, 2000, 10000);
    private readonly Guid _instance = Guid.NewGuid();
    private int _calls;
    public void Dispose() => _folder.Delete(true);

    private PatchJournal Open() => new(_folder.FullName, "lab", _options.NodeId, TimeProvider.System);

    private StepRequest Request(PatchJournal journal) => new(_session.ServerEpoch, _session.SessionId,
        new(Guid.NewGuid(), Guid.NewGuid(), "lab", _options.NodeId, 1, journal.Id, AgentProtocol.Patch,
            DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeMilliseconds()));

    private Task<ServiceReading> Read(CancellationToken token)
    {
        _calls++;
        return Task.FromResult(new ServiceReading(AgentProtocol.Patch, ObservedState.Running, _instance, 0));
    }

    [Fact]
    public async Task ReopenReturnsOriginalResultWithoutRepeatingObservation()
    {
        var journal = Open();
        var request = Request(journal);
        var reply = await journal.Handle(_session, request, Read, default);
        Assert.Equal(StepOutcome.Observed, reply.Outcome);
        Assert.Equal(_instance, reply.InstanceIdentity);
        var restart = Open();
        Assert.Equal(journal.Id, restart.Id);
        var next = _session with { SessionId = Guid.NewGuid(), ServerEpoch = Guid.NewGuid() };
        var lookup = new StepRequest(next.ServerEpoch, next.SessionId, request.Step);
        Assert.Equal(reply with { Request = lookup }, await restart.Handle(next, lookup, null, default));
        Assert.Equal(reply with { Request = lookup }, await restart.Handle(next, lookup, Read, default));
        var conflict = lookup with { Step = lookup.Step with { OperationId = Guid.NewGuid() } };
        Assert.Equal(StepOutcome.Conflict, (await restart.Handle(next, conflict, Read, default)).Outcome);
        Assert.Equal(1, _calls);
    }

    [Fact]
    public async Task StartedIsDurableBeforeObservationAndRemainsUnknownOnFailure()
    {
        var journal = Open();
        var request = Request(journal);
        await Assert.ThrowsAsync<IOException>(() => journal.Handle(_session, request, async token =>
        {
            Assert.Equal(StepOutcome.Unknown, (await Open().Handle(_session, request, Read, token)).Outcome);
            throw new IOException("interrupted");
        }, default));
        Assert.Equal(StepOutcome.Unknown, (await Open().Handle(_session, request, Read, default)).Outcome);
        Assert.Equal(0, _calls);
    }

    [Fact]
    public async Task ReadMissExpiryAndInvalidScopeCannotInvokeObserver()
    {
        var journal = Open();
        var request = Request(journal);
        Assert.Equal(StepOutcome.Missing, (await journal.Handle(_session, request, null, default)).Outcome);
        var expired = request with { Step = request.Step with { StartByUtcMs = 1 } };
        Assert.Equal(StepOutcome.Expired, (await journal.Handle(_session, expired, Read, default)).Outcome);
        Assert.Equal(StepOutcome.Missing, (await journal.Handle(_session, expired, null, default)).Outcome);
        var step = request.Step;
        foreach (var invalid in new[] { request with { ServerEpoch = Guid.NewGuid() },
            request with { SessionId = Guid.NewGuid() }, request with { Step = step with { JournalId = Guid.NewGuid() } },
            request with { Step = step with { BindingRevision = 2 } }, request with { Step = step with { ServiceId = 42 } },
            request with { Step = step with { NodeId = Guid.NewGuid() } }, request with { Step = step with { EnvironmentId = "prod" } } })
            await Assert.ThrowsAsync<InvalidDataException>(() => journal.Handle(_session, invalid, Read, default));
        Assert.Throws<InvalidDataException>(() => new PatchJournal(_folder.FullName, "prod", _options.NodeId, TimeProvider.System));
        Assert.Equal(0, _calls);
    }

    [Fact]
    public void RecoveryWaitsForTheOriginalVolumeWithoutCreatingFiles()
    {
        var path = Path.Combine(_folder.FullName, "steps.db");
        var original = Open();
        File.Move(path, path + ".saved");
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => new PatchJournal(
            _folder.FullName, "lab", _options.NodeId, TimeProvider.System, createIfMissing: false));
        Assert.False(File.Exists(path));
        File.Move(path + ".saved", path);
        var recovered = new PatchJournal(_folder.FullName, "lab", _options.NodeId, TimeProvider.System, createIfMissing: false);
        Assert.Equal(original.Id, recovered.Id);
        Assert.Equal(JournalHealth.Readable, original.Health());
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(_folder.FullName);
            File.SetUnixFileMode(_folder.FullName, mode | UnixFileMode.OtherRead);
            Assert.Equal(JournalHealth.Unavailable, original.Health());
            File.SetUnixFileMode(_folder.FullName, mode);
            Assert.Equal(JournalHealth.Readable, original.Health());
        }
    }

    [Fact]
    public async Task LostDatabaseDoesNotGetRecreatedByAnActiveSession()
    {
        var journal = Open();
        var request = Request(journal);
        var path = Path.Combine(_folder.FullName, "steps.db");
        Assert.Equal(JournalHealth.Readable, journal.Health());
        File.Move(path, path + ".old");
        Assert.Equal(JournalHealth.Unavailable, journal.Health());
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => journal.Handle(_session, request, Read, default));
        Assert.False(File.Exists(path));
        Assert.NotEqual(journal.Id, Open().Id);
        Assert.Equal(JournalHealth.Unavailable, journal.Health());
        await Assert.ThrowsAsync<InvalidDataException>(() => journal.Handle(_session, request, Read, default));
        Assert.Equal(0, _calls);
    }

    [Fact]
    public async Task UnavailableIsFinalEvenIfObserverRecovers()
    {
        var journal = Open();
        var request = Request(journal);
        var reply = await journal.Handle(_session, request, _ => Task.FromResult(
            new ServiceReading(AgentProtocol.Patch, ObservedState.Unknown, null, 0)), default);
        Assert.Equal(StepOutcome.Unavailable, reply.Outcome);
        Assert.Equal(reply, await Open().Handle(_session, request, Read, default));
        Assert.Equal(0, _calls);
    }

    [Fact]
    public async Task DisconnectedSessionCannotCommitAResultAndMissingStepNeverTriggersReplay()
    {
        await using var db = new ControlDb(new DbContextOptionsBuilder<ControlDb>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await Upgrade.Initialize(db);
        var registry = new AgentSessions(_options, TimeProvider.System);
        var pin = new string('A', 64);
        await registry.Register(db, pin);
        registry.Update(await db.AgentBindings.AsNoTracking().SingleAsync(), true);
        var host = new AgentProbes(_options, registry, TimeProvider.System);
        var row = await host.Lookup(db, Guid.NewGuid(), true, default);
        var hello = new AgentHello(1, "lab", _options.NodeId, Guid.NewGuid(), "0.5.0") { JournalId = Guid.NewGuid() };
        var epoch = Guid.NewGuid();
        void Connect(string connection)
        {
            var session = registry.Open(hello, epoch, connection, pin, DateTimeOffset.MaxValue, () => { });
            registry.Report(connection, new(session.SessionId, 1, 1, [new(1281, ObservedState.Unknown, null, 0)]));
        }
        Connect("first");
        await host.ProcessNext(db, epoch, (_, method, req, _) =>
        {
            Assert.Equal("ObservePatch", method);
            registry.Close("first");
            Connect("second");
            return Task.FromResult(new StepReply(req, StepOutcome.Observed, ObservedState.Running, _instance));
        }, default);
        Assert.Equal(ProbeStatus.Issued, row.Status);
        Assert.Null(row.InstanceIdentity);
        await Assert.ThrowsAsync<InvalidDataException>(() => host.ProcessNext(db, epoch, (_, method, req, _) =>
        {
            Assert.Equal("ReadStep", method);
            return Task.FromResult(new StepReply(req with { Step = req.Step with { StepId = Guid.NewGuid() } },
                StepOutcome.Observed, ObservedState.Running, _instance));
        }, default));
        Assert.Equal(ProbeStatus.Issued, row.Status);
        await host.ProcessNext(db, epoch, (link, method, req, _) =>
        {
            Assert.Equal("second", link);
            Assert.Equal("ReadStep", method);
            return Task.FromResult(new StepReply(req, StepOutcome.Missing));
        }, default);
        Assert.Equal(ProbeStatus.Unknown, row.Status);
        Assert.Null(row.InstanceIdentity);
        await host.ProcessNext(db, epoch, (_, _, _, _) => throw new InvalidOperationException(), default);
    }

    // Shared by the SQLite and SQL Server host scenarios. Discard the first result after both commits.
    internal static async Task LostReply(ControlDb db, CancellationToken token)
    {
        using var test = new AgentProbeTests();
        var options = test._options;
        var journal = test.Open();
        var pin = new string('A', 64);
        var registry = new AgentSessions(options, TimeProvider.System);
        await registry.Register(db, pin);
        async Task<AgentSession> Connect(Guid journalId)
        {
            registry.Update(await db.AgentBindings.AsNoTracking().SingleAsync(b => b.EnvironmentId == options.EnvironmentId, token), true);
            var hello = new AgentHello(1, "lab", options.NodeId, Guid.NewGuid(), "0.5.0") { JournalId = journalId };
            var session = registry.Open(hello, Guid.NewGuid(), "link", pin, DateTimeOffset.MaxValue, () => { });
            registry.Report("link", new(session.SessionId, session.BindingRevision, 1,
                [new(AgentProtocol.Patch, ObservedState.Unknown, null, 0)]));
            return session;
        }
        var original = await Connect(journal.Id);
        var host = new AgentProbes(options, registry, TimeProvider.System);
        var id = Guid.NewGuid();
        var queued = await host.Lookup(db, id, true, token);
        await Assert.ThrowsAsync<IOException>(() => host.ProcessNext(db, original.ServerEpoch, async (_, method, req, ct) =>
        {
            Assert.Equal("ObservePatch", method);
            Assert.Equal(ProbeStatus.Issued, (await db.AgentProbes.AsNoTracking().SingleAsync(r => r.OperationId == id, ct)).Status);
            await journal.Handle(original, req, test.Read, ct);
            throw new IOException("reply lost");
        }, token));
        db.ChangeTracker.Clear();
        registry = new AgentSessions(options, TimeProvider.System);
        host = new AgentProbes(options, registry, TimeProvider.System);
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.Rotate(db, pin, new string('B', 64)));
        var next = await Connect(journal.Id);
        await host.ProcessNext(db, next.ServerEpoch, (_, method, req, ct) =>
        {
            Assert.Equal("ReadStep", method);
            return test.Open().Handle(next, req, null, ct);
        }, token);
        db.ChangeTracker.Clear();
        var result = await host.Lookup(db, id, true, token);
        Assert.Equal(queued.StepId, result.StepId);
        Assert.Equal(ProbeStatus.Observed, result.Status);
        Assert.Equal(test._instance, result.InstanceIdentity);
        Assert.Equal(1, test._calls);
        Assert.Equal(3, await db.Audit.CountAsync(a => a.OperationId == id && a.Action == "Agent.Probe", token));
        await registry.Rotate(db, pin, new string('B', 64));
        pin = new string('B', 64);
        db.ChangeTracker.Clear();
        await registry.Rotate(db, pin, new string('C', 64));
        pin = new string('C', 64);
        db.ChangeTracker.Clear();
        var rotated = await Connect(journal.Id);
        Assert.Equal(3, rotated.BindingRevision);
        Assert.Equal(AgentJournalStatus.Advertised, (await host.Describe(db, null, token)).Journal);
        registry.Close("link");
        var replacement = await Connect(Guid.NewGuid());
        Assert.Equal(AgentJournalStatus.Changed, (await host.Describe(db, null, token)).Journal);
        var changed = await host.Lookup(db, Guid.NewGuid(), true, token);
        await host.ProcessNext(db, replacement.ServerEpoch, (_, _, _, _) => throw new InvalidOperationException(), token);
        Assert.Equal(ProbeStatus.JournalChanged, changed.Status);
        var revoked = await host.Lookup(db, Guid.NewGuid(), true, token);
        await registry.Register(db, null);
        await host.ProcessNext(db, replacement.ServerEpoch, (_, _, _, _) => throw new InvalidOperationException(), token);
        Assert.Equal(ProbeStatus.BindingChanged, revoked.Status);
    }

    [Fact]
    public async Task MigratedJournalRecoversMissingReply()
    {
        await using var db = new ControlDb(new DbContextOptionsBuilder<ControlDb>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await Upgrade.Initialize(db);
        await db.Database.ExecuteSqlRawAsync("DROP TABLE AgentProbes");
        await Upgrade.Initialize(db);
        await Upgrade.Initialize(db);
        await LostReply(db, default);
    }
}
