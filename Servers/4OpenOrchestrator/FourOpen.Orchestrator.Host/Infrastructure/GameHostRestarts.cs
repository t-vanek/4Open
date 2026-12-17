using System.Text.Json;
using FourOpen.Communication;
using FourOpen.Communication.GameHost;
using FourOpen.Game.Configuration;
using Microsoft.Data.Sqlite;

namespace FourOpen.Orchestrator.Host.Infrastructure;

internal sealed record HostBudget(string Node, int Workers, int Regions, long QueueBytes);
internal sealed record InstalledWorld(GameScope Scope, long Revision, string YamlHash, string PackageSet,
    string ConnectionRef, string PolicyHash, HostBudget[] Budgets);
internal sealed record RestartTarget(Guid OperationId, ServiceRoute Route);
internal sealed record RestartPlan(Guid PlanId, Guid OperatorId, DateTimeOffset ExpiresAt,
    string WorldHash, RestartTarget[] Targets,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    long Revision = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? InventoryHash = null)
{
    internal string Approval => Names.Hash(this);
}
internal sealed record RestartStatus(string Service, Guid OperationId, HostOutcome? Outcome);
internal sealed record RestartDetail(RestartPlan Plan, string Phase, RestartStatus[] Steps);

/// <summary>Only agent connections can be registered. No path to Docker or an individual
/// game service exists here, including when both processes live on the same machine.</summary>
internal interface IGameAgent
{
    AgentSession Link { get; }
    Task<GameEnvelope> ExchangeAsync(GameEnvelope frame, CancellationToken token);
}

internal sealed class GameAgentConnection(AgentSession session, PeerChannel channel) : IGameAgent
{
    private readonly SemaphoreSlim _exchange = new(1, 1);
    public AgentSession Link { get; } = session.Agent == channel.AuthenticatedPeer
        ? session : throw new InvalidDataException("Agent certificate does not match the session.");

    public async Task<GameEnvelope> ExchangeAsync(GameEnvelope frame, CancellationToken token)
    {
        await _exchange.WaitAsync(token);
        try
        {
            await channel.WriteAsync(frame, token);
            return await channel.ReadAsync(token);
        }
        finally { _exchange.Release(); }
    }
}

/// <summary>Local v2 profile. Only restart an already approved, installed world. Input YAML
/// never grants rights or selects an endpoint. A null result means the step was never issued.</summary>
internal sealed class GameHostRestarts
{
    private readonly GameDirectory _directory;
    private readonly Func<Guid, InstalledWorld?> _policy;
    private readonly Func<PeerIdentity, IGameAgent?> _connect;
    private readonly TimeProvider _clock;
    private readonly string _connection;
    private readonly string _scope;
    private readonly string _writer;

    internal GameHostRestarts(string journalDirectory, GameDirectory directory, Func<Guid, InstalledWorld?> policy,
        Func<PeerIdentity, IGameAgent?> connect, TimeProvider clock)
    {
        _directory = directory;
        _policy = policy;
        _connect = connect;
        _clock = clock;
        _scope = Names.Hash(directory.Controller);
        Directory.CreateDirectory(journalDirectory);
        _writer = Path.Combine(journalDirectory, _scope + ".lock");
        _connection = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(journalDirectory, "game-host-v2.db"), Pooling = false
        }.ToString();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Plans(
                Id TEXT PRIMARY KEY, Scope TEXT NOT NULL, Payload TEXT NOT NULL, Started INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS Attempts(
                Operation TEXT PRIMARY KEY, Plan TEXT NOT NULL REFERENCES Plans(Id),
                Issued TEXT NOT NULL, Finished TEXT, Outcome INTEGER NOT NULL);
            """;
        cmd.ExecuteNonQuery();
    }

    // One writer during a group (including gaps between target acknowledgements).
    // A crash releases the file lease. The durable Started flag then forces a status query.
    private FileStream Acquire() => File.Open(_writer, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connection);
        try
        {
            db.Open();
            using var configure = db.CreateCommand();
            configure.CommandText = "PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON";
            configure.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private InstalledWorld Authorized(Guid actor)
    {
        if (actor == Guid.Empty || _policy(actor) is not { } world || world.Scope != _directory.Controller.Scope)
            throw new UnauthorizedAccessException("Game Host control is not permitted.");
        return world;
    }

    internal string Draft(Guid actor, string yaml)
    {
        if (Authorized(actor).YamlHash != Names.Hash(yaml))
            throw new InvalidDataException("The installed revision changed.");
        return yaml;
    }

    // Read plans and their steps in a single SQLite snapshot. A status read must
    // never acquire a restart lease, send a command, or acknowledge a missing result.
    internal RestartDetail[] History(Guid actor, Guid? planId = null)
    {
        _ = Authorized(actor);
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT Payload, Started FROM Plans WHERE Scope=$scope
            AND json_extract(Payload, '$.OperatorId')=$actor AND ($id IS NULL OR Id=$id)
            ORDER BY rowid DESC LIMIT 20
            """;
        cmd.Parameters.AddWithValue("$scope", _scope);
        cmd.Parameters.AddWithValue("$actor", actor.ToString("D"));
        cmd.Parameters.AddWithValue("$id", (object?)planId ?? DBNull.Value);
        List<(RestartPlan Plan, string Phase)> rows = [];
        using (var result = cmd.ExecuteReader())
            while (result.Read())
            {
                var plan = JsonSerializer.Deserialize<RestartPlan>(result.GetString(0));
                if (plan == null || plan.OperatorId != actor || planId.HasValue && plan.PlanId != planId)
                    throw new InvalidDataException("Invalid restart journal.");
                rows.Add((plan, result.GetInt32(1) switch
                {
                    0 => "Preview", 1 => "Pending", 2 => "Closed",
                    _ => throw new InvalidDataException("Invalid restart state.")
                }));
            }
        if (planId.HasValue && rows.Count != 1) throw new UnauthorizedAccessException("Unknown plan or operator.");
        return rows.Select(r => new RestartDetail(r.Plan, r.Phase, Status(r.Plan, db, tx))).ToArray();
    }

    internal RestartPlan Preview(Guid actor, string yaml) => Prepare(actor, yaml, null);

    internal RestartPlan PreviewHost(Guid actor, string yaml, string service)
    {
        // A missing selector must never silently turn a single restart into a group.
        if (!Names.Valid(service)) throw new InvalidDataException("A single Game Host name is required.");
        return Prepare(actor, yaml, service);
    }

    private RestartPlan Prepare(Guid actor, string yaml, string? service)
    {
        var world = Authorized(actor);
        var document = GameWorldManifest.Read(yaml);
        var spec = document.Spec;
        if (world.YamlHash != Names.Hash(yaml) || world.Revision != document.Metadata.BaseRevision ||
            world.Scope != new GameScope(document.Metadata.Environment, document.Metadata.Name) ||
            world.PackageSet != spec.PackageSet || world.ConnectionRef != spec.Database.ConnectionRef ||
            !GameDirectory.Digest(world.PolicyHash))
            throw new InvalidDataException("Only the installed GameWorld revision can be restarted.");

        var targets = _directory.Discover(Capability.Restart);
        var declared = _directory.Assignments.Where(g => g.Role == PeerRole.GameHost).Select(g => g.ServiceId);
        if (!declared.SequenceEqual(targets.Select(r => r.Service.Id)) ||
            targets.Length < spec.Placement.MinHosts || targets.Length > spec.Placement.MaxHosts)
            throw new InvalidDataException("An approved host is missing, unavailable or outside the host limits.");
        foreach (var group in targets.GroupBy(t => t.Link.NodeId))
        {
            var budget = world.Budgets.SingleOrDefault(b => b.Node == group.Key);
            // The local profile reserves at least one region per channel on each assigned host.
            if (budget == null || !spec.Placement.EligibleNodes.Contains(group.Key) ||
                budget.Workers / group.Count() < spec.Runtime.WorkerThreads ||
                budget.Regions / group.Count() < spec.Channels.Length ||
                budget.QueueBytes / group.Count() / spec.Channels.Length < spec.Runtime.Mailbox.MaxBytesPerRegion)
                throw new InvalidDataException("Insufficient node capacity for the installed world.");
        }

        // Validate placement and capacity against the *whole* installed inventory.
        // Only the chosen service is granted an operation ID and a restart command.
        var selected = service == null ? targets : targets.Where(t => t.Service.Id == service).ToArray();
        if (service != null && selected.Length != 1)
            throw new InvalidDataException("The selected Game Host is not installed.");
        var plan = new RestartPlan(Guid.NewGuid(), actor, _clock.GetUtcNow().AddSeconds(30), Names.Hash(world),
            selected.Select(r => new RestartTarget(Guid.NewGuid(), r)).ToArray(), world.Revision,
            service == null ? null : Names.Hash(targets));
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO Plans (Id, Scope, Payload) VALUES ($id, $scope, $json)";
        cmd.Parameters.AddWithValue("$id", plan.PlanId);
        cmd.Parameters.AddWithValue("$scope", _scope);
        cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(plan));
        cmd.ExecuteNonQuery();
        return plan;
    }

    private RestartPlan Load(Guid actor, Guid planId)
    {
        _ = Authorized(actor);
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Payload FROM Plans WHERE Id=$id AND Scope=$scope";
        cmd.Parameters.AddWithValue("$id", planId);
        cmd.Parameters.AddWithValue("$scope", _scope);
        if (cmd.ExecuteScalar() is not string json || JsonSerializer.Deserialize<RestartPlan>(json) is not { } plan ||
            plan.OperatorId != actor || plan.PlanId != planId)
            throw new UnauthorizedAccessException("Unknown plan or operator.");
        return plan;
    }

    private void CheckCurrent(RestartPlan plan, int index)
    {
        // Resolving an operator's permissions can block. Read the directory afterwards,
        // so an agent reconnect during that check invalidates the whole remaining group.
        var current = Names.Hash(Authorized(plan.OperatorId));
        var actual = _directory.Discover(Capability.Restart);
        // A previously successful restart is expected to change that process. Every
        // remaining target must still be the approved incarnation and connection.
        bool changed = plan.InventoryHash is { } inventory
            ? plan.Targets.Length != 1 || Names.Hash(actual) != inventory
            : actual.Any(r => !plan.Targets.Any(t => t.Route.Service == r.Service));
        if (changed || plan.WorldHash != current || plan.ExpiresAt <= _clock.GetUtcNow() ||
            !plan.Targets.Skip(index).All(t => actual.Contains(t.Route)))
            throw new InvalidDataException("The plan, agent session or inventory changed. Preview again.");
    }

    internal async Task<RestartStatus[]> ConfirmAsync(Guid actor, Guid planId, string approval,
        CancellationToken token = default, Func<Task<bool>>? stillAllowed = null)
    {
        using var lease = Acquire();
        var plan = Load(actor, planId);
        if (approval != plan.Approval) throw new InvalidDataException("Approval does not match the plan.");
        CheckCurrent(plan, 0);
        using (var db = Open())
        using (var claim = db.CreateCommand())
        {
            // Reserve the entire group before the first send. A crashed controller only
            // looks up issued steps. It cannot replay an earlier confirmation.
            claim.CommandText = """
                UPDATE Plans SET Started=1
                 WHERE Id=$id AND Started=0 AND NOT EXISTS
                       (SELECT 1 FROM Plans WHERE Scope=$scope AND Started=1)
                """;
            claim.Parameters.AddWithValue("$id", planId);
            claim.Parameters.AddWithValue("$scope", _scope);
            if (claim.ExecuteNonQuery() != 1) throw new InvalidOperationException("Plan issued or a restart is unresolved.");
        }
        try
        {
            for (int i = 0; i < plan.Targets.Length; ++i)
            {
                token.ThrowIfCancellationRequested();
                CheckCurrent(plan, i);
                var target = plan.Targets[i];
                var agent = _connect(target.Route.Link.Agent);
                CheckCurrent(plan, i);
                var outcome = HostOutcome.Unavailable;
                if (agent?.Link == target.Route.Link)
                {
                    Record(planId, target.OperationId, null);
                    // The durable reservation can wait for a SQLite writer. A revocation
                    // during that wait is a definite refusal, since nothing has been sent.
                    try
                    {
                        if (stillAllowed != null && !await stillAllowed()) throw new UnauthorizedAccessException();
                        CheckCurrent(plan, i);
                        token.ThrowIfCancellationRequested();
                    }
                    catch (UnauthorizedAccessException)
                    {
                        Record(planId, target.OperationId, HostOutcome.Denied);
                        throw;
                    }
                    catch (InvalidDataException)
                    {
                        Record(planId, target.OperationId, HostOutcome.Conflict);
                        throw;
                    }
                    catch
                    {
                        // This cancellation or failed permission lookup happened before
                        // handing anything to the transport. No agent receipt can exist.
                        Record(planId, target.OperationId, HostOutcome.Unavailable);
                        throw;
                    }
                    outcome = await SendAsync(agent, plan, target, lookup: false, token);
                }
                Record(planId, target.OperationId, outcome);
                if (outcome != HostOutcome.Succeeded) break;
            }
        }
        finally { Finish(planId); }
        _ = Authorized(actor);
        return Status(plan);
    }

    private void Record(Guid plan, Guid operation, HostOutcome? outcome)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Attempts (Operation, Plan, Issued, Finished, Outcome)
            VALUES ($operation, $plan, $now, $finished, $outcome)
            ON CONFLICT(Operation) DO UPDATE SET Outcome=excluded.Outcome, Finished=excluded.Finished
            WHERE Attempts.Plan=$plan AND Attempts.Outcome=$unknown
            """;
        var now = _clock.GetUtcNow();
        cmd.Parameters.AddWithValue("$plan", plan);
        cmd.Parameters.AddWithValue("$operation", operation);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$finished", outcome is null or HostOutcome.Unknown ? DBNull.Value : now);
        cmd.Parameters.AddWithValue("$outcome", (int)(outcome ?? HostOutcome.Unknown));
        cmd.Parameters.AddWithValue("$unknown", (int)HostOutcome.Unknown);
        cmd.ExecuteNonQuery();
    }

    private async Task<HostOutcome> SendAsync(IGameAgent agent, RestartPlan plan, RestartTarget target,
        bool lookup, CancellationToken token)
    {
        var route = target.Route;
        var order = new HostRestart(plan.PlanId, plan.OperatorId, plan.Approval, route, plan.ExpiresAt);
        var request = new GameEnvelope(GameWire.Version, lookup ? "host.lookup" : "host.restart", 1,
            _directory.Controller, route.Link.Agent, Guid.NewGuid(), Guid.NewGuid(),
            lookup ? _clock.GetUtcNow().AddSeconds(15) : plan.ExpiresAt, route.AssignmentRevision,
            GameWire.WritePayload(order), target.OperationId, Generation: route.Generation);
        // Before ExchangeAsync a local rejection has a definite outcome. After handoff
        // even cancellation may mean the agent has already completed the operation.
        try { GameWire.Validate(request, _directory.Controller, agent.Link.Agent, _clock.GetUtcNow()); }
        catch (InvalidDataException) { return lookup ? HostOutcome.Unknown : HostOutcome.Conflict; }
        if (token.IsCancellationRequested) return lookup ? HostOutcome.Unknown : HostOutcome.Unavailable;
        try
        {
            var reply = await agent.ExchangeAsync(request, token);
            GameWire.Validate(reply, agent.Link.Agent, _directory.Controller, _clock.GetUtcNow());
            if (reply.Kind != "host.result" || reply.OperationId != target.OperationId ||
                reply.CorrelationId != request.CorrelationId || reply.AssignmentRevision != request.AssignmentRevision ||
                reply.Generation != request.Generation) return HostOutcome.Unknown;
            var result = GameWire.ReadPayload<HostResult>(reply);
            if ((lookup || result.Outcome == HostOutcome.Succeeded) && !result.Recorded)
                return HostOutcome.Unknown;
            return result.OperationId == target.OperationId && result.Fingerprint == Names.Hash(order) &&
                Enum.IsDefined(result.Outcome) ? result.Outcome : HostOutcome.Unknown;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException
            or System.Net.Sockets.SocketException or TimeoutException or ObjectDisposedException)
        {
            return HostOutcome.Unknown;
        }
    }

    private void Finish(Guid planId)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE Plans SET Started=2 WHERE Id=$id AND Started=1
              AND NOT EXISTS(SELECT 1 FROM Attempts WHERE Plan=$id AND Outcome=$unknown)
            """;
        cmd.Parameters.AddWithValue("$id", planId);
        cmd.Parameters.AddWithValue("$unknown", (int)HostOutcome.Unknown);
        cmd.ExecuteNonQuery();
    }

    private RestartStatus[] Status(RestartPlan plan)
    {
        using var db = Open();
        return Status(plan, db, null);
    }

    private static RestartStatus[] Status(RestartPlan plan, SqliteConnection db, SqliteTransaction? tx)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT Operation, Outcome FROM Attempts WHERE Plan=$plan";
        cmd.Parameters.AddWithValue("$plan", plan.PlanId);
        using var rows = cmd.ExecuteReader();
        var outcomes = new Dictionary<Guid, HostOutcome?>();
        while (rows.Read()) outcomes.Add(rows.GetGuid(0), (HostOutcome)rows.GetInt32(1));
        return plan.Targets.Select(t => new RestartStatus(t.Route.Service.Id, t.OperationId,
            outcomes.GetValueOrDefault(t.OperationId))).ToArray();
    }

    internal async Task<RestartStatus[]> VerifyAsync(Guid actor, Guid planId, CancellationToken token = default,
        Func<Task<bool>>? stillAllowed = null)
    {
        using var lease = Acquire();
        var plan = Load(actor, planId);
        var statuses = Status(plan);
        for (int i = 0; i < statuses.Length; ++i)
        {
            if (statuses[i].Outcome != HostOutcome.Unknown) continue;
            var target = plan.Targets[i];
            if (_connect(target.Route.Link.Agent) is not { } agent ||
                agent.Link.Agent != target.Route.Link.Agent || agent.Link.NodeId != target.Route.Link.NodeId) continue;
            if (stillAllowed != null && !await stillAllowed()) throw new UnauthorizedAccessException();
            _ = Authorized(actor);
            var result = await SendAsync(agent, plan, target, lookup: true, token);
            if (result != HostOutcome.Unknown) Record(planId, target.OperationId, result);
        }
        Finish(planId);
        _ = Authorized(actor);
        return Status(plan);
    }
}
