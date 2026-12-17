using FourOpen.Communication;
using FourOpen.Communication.GameHost;
using Microsoft.Data.Sqlite;

namespace FourOpen.Agent.Worker;

/// <summary>One authenticated Agent session. Only the local adapter can inspect or restart a host.</summary>
internal sealed class GameHostControl(PatchJournal journal, PeerIdentity controller, AgentSession session,
    Func<HostRestart, bool> allowed, Func<string, ServiceRoute?> observe,
    Func<HostRestart, CancellationToken, Task<bool>> restart, TimeProvider clock)
{
    internal async Task<GameEnvelope> HandleAsync(PeerIdentity authenticated, GameEnvelope request,
        CancellationToken token = default)
    {
        GameWire.Validate(request, authenticated, session.Agent, clock.GetUtcNow());
        if (authenticated != controller || request.Kind is not ("host.restart" or "host.lookup"))
            throw new InvalidDataException("Unexpected controller or command.");
        token.ThrowIfCancellationRequested();
        var command = GameWire.ReadPayload<HostRestart>(request);
        var id = request.OperationId!.Value;
        var fingerprint = Names.Hash(command);
        var result = await ResolveAsync(request, command, id, fingerprint, token);
        return new(GameWire.Version, "host.result", 1, session.Agent, controller, Guid.NewGuid(),
            request.CorrelationId, clock.GetUtcNow().AddSeconds(15), request.AssignmentRevision,
            GameWire.WritePayload(result), id, Generation: request.Generation);
    }

    private bool Authorized(HostRestart command)
    {
        var target = command.Target;
        return command.PlanId != Guid.Empty && command.OperatorId != Guid.Empty &&
            command.Approval is { Length: 64 } && command.Approval.All(char.IsAsciiHexDigitUpper) &&
            target is { Link: { } link, Service.Role: PeerRole.GameHost } &&
            target.Service.Scope == controller.Scope && Names.Valid(target.Service.Id) &&
            target.Capabilities == (Capability.Simulation | Capability.Restart) &&
            target.ContainerId is { Length: 64 } && target.ContainerId.All(char.IsAsciiHexDigitLower) &&
            target.Digest is { Length: 64 } && target.Digest.All(char.IsAsciiHexDigitUpper) &&
            target.ProcessId != Guid.Empty && Names.Valid(link.NodeId) && link.NodeId == session.NodeId &&
            link.Agent == session.Agent && link.SessionId != Guid.Empty && link.BootId != Guid.Empty &&
            session.SessionId != Guid.Empty && session.BootId != Guid.Empty && allowed(command);
    }

    private HostOutcome? Inspect(ServiceRoute target, DateTimeOffset deadline)
    {
        if (target.Link != session) return HostOutcome.Conflict;
        if (deadline <= clock.GetUtcNow()) return HostOutcome.Denied;
        var current = observe(target.Service.Id);
        if (current == null) return HostOutcome.Unavailable;
        return current == target ? null : HostOutcome.Conflict;
    }

    private async Task<HostResult> ResolveAsync(GameEnvelope request, HostRestart command, Guid id,
        string fingerprint, CancellationToken token)
    {
        if (!Authorized(command)) return new(id, fingerprint, HostOutcome.Denied);
        if (command.Target.AssignmentRevision != request.AssignmentRevision || command.Target.Generation != request.Generation)
            return new(id, fingerprint, HostOutcome.Conflict);

        bool reserved = false;
        try
        {
            // A restart changes the process it addressed. Resolve a duplicate by its original
            // identity and approval before comparing the current process or connection.
            var previous = journal.HostStep(controller, session, id, command, fingerprint, reserve: false);
            if (previous != null) return previous;
            if (request.Kind == "host.lookup") return new(id, fingerprint, HostOutcome.Unknown);
            var end = request.Deadline < command.ExpiresAt ? request.Deadline : command.ExpiresAt;
            if (Inspect(command.Target, end) is { } refusal) return new(id, fingerprint, refusal);
            token.ThrowIfCancellationRequested();
            previous = journal.HostStep(controller, session, id, command, fingerprint, reserve: true);
            if (previous != null) return previous;
            reserved = true;
            var result = await ExecuteAsync(command, end, token);
            return journal.FinishHostStep(controller, id, fingerprint, result);
        }
        catch (Exception error) when (error is SqliteException or IOException or InvalidDataException
            or UnauthorizedAccessException or HttpRequestException or TimeoutException)
        {
            return new(id, fingerprint, reserved ? HostOutcome.Unknown : HostOutcome.Unavailable);
        }
    }

    private async Task<HostOutcome> ExecuteAsync(HostRestart command, DateTimeOffset deadline, CancellationToken token)
    {
        if (Inspect(command.Target, deadline) is { } changed) return changed;
        // The last observation can block while the operator's role is revoked.
        if (!allowed(command)) return HostOutcome.Denied;
        var remaining = deadline - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) return HostOutcome.Denied;
        using var timeout = new CancellationTokenSource(remaining, clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            bool confirmed = await restart(command, stop.Token).WaitAsync(stop.Token);
            return confirmed ? HostOutcome.Succeeded : HostOutcome.Unknown;
        }
        catch (Exception) { return HostOutcome.Unknown; } // the adapter may already have applied the restart
    }
}

internal sealed partial class PatchJournal
{
    // Open verifies the original private journal, environment and physical node GUID. Bind
    // the v2 node name and stable agent id on first use. Connections and boot ids may change.
    // Null means absent on lookup or exclusively reserved on insert.
    internal HostResult? HostStep(PeerIdentity controller, AgentSession session, Guid id, HostRestart command,
        string fingerprint, bool reserve)
    {
        if (controller.Scope.Environment != _environment) return new(id, fingerprint, HostOutcome.Denied);
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: !reserve);
        using var sql = db.CreateCommand();
        sql.Transaction = tx;
        sql.Parameters.AddWithValue("$node", session.NodeId);
        sql.Parameters.AddWithValue("$agent", session.Agent.Id);
        sql.Parameters.AddWithValue("$world", controller.Scope.World);
        sql.Parameters.AddWithValue("$id", id);
        sql.CommandText = "SELECT count(*) FROM sqlite_schema WHERE name IN ('GameHostOwner','GameHostSteps')";
        long tables = (long)sql.ExecuteScalar()!;
        if (tables == 0)
        {
            if (!reserve) return null;
            sql.CommandText = """
                CREATE TABLE GameHostOwner(Id INTEGER PRIMARY KEY CHECK(Id=1), Node TEXT NOT NULL, Agent TEXT NOT NULL);
                INSERT INTO GameHostOwner VALUES(1, $node, $agent);
                CREATE TABLE GameHostSteps(
                    World TEXT NOT NULL, OperationId TEXT NOT NULL, Controller TEXT NOT NULL, PlanId TEXT NOT NULL,
                    Service TEXT NOT NULL, Digest TEXT NOT NULL, StartedMs INTEGER NOT NULL, FinishedMs INTEGER,
                    Outcome INTEGER, PRIMARY KEY(World, OperationId), UNIQUE(World, PlanId, Service));
                """;
            sql.ExecuteNonQuery();
        }
        else if (tables != 2) return new(id, fingerprint, HostOutcome.Unavailable);
        sql.CommandText = "SELECT 1 FROM GameHostOwner WHERE Id=1 AND Node=$node AND Agent=$agent";
        if (sql.ExecuteScalar() == null) return new(id, fingerprint, HostOutcome.Denied);
        if (reserve)
        {
            // A new plan must not bypass the uncertainty of a previously started restart.
            // The partial index also protects concurrent requests from other connections.
            sql.CommandText = $"""
                CREATE UNIQUE INDEX IF NOT EXISTS GameHostPending ON GameHostSteps(World, Service)
                WHERE Outcome IS NULL OR Outcome={(int)HostOutcome.Unknown}
                """;
            sql.ExecuteNonQuery();
            sql.CommandText = """
                INSERT INTO GameHostSteps(World,OperationId,Controller,PlanId,Service,Digest,StartedMs)
                VALUES ($world,$id,$controller,$plan,$service,$digest,$now) ON CONFLICT DO NOTHING
                """;
            sql.Parameters.AddWithValue("$controller", controller.Id);
            sql.Parameters.AddWithValue("$plan", command.PlanId);
            sql.Parameters.AddWithValue("$service", command.Target.Service.Id);
            sql.Parameters.AddWithValue("$digest", fingerprint);
            sql.Parameters.AddWithValue("$now", _clock.GetUtcNow().ToUnixTimeMilliseconds());
            if (sql.ExecuteNonQuery() == 1)
            {
                tx.Commit(); // release the SQLite writer before calling the external adapter
                return null;
            }
        }
        sql.CommandText = """
            SELECT Controller,Digest,Outcome,FinishedMs FROM GameHostSteps WHERE World=$world AND OperationId=$id
            """;
        using var row = sql.ExecuteReader();
        if (!row.Read()) return reserve ? new(id, fingerprint, HostOutcome.Conflict) : null;
        if (row.GetString(0) != controller.Id) return new(id, fingerprint, HostOutcome.Denied);
        if (row.GetString(1) != fingerprint) return new(id, fingerprint, HostOutcome.Conflict);
        if (row.IsDBNull(2) || row.IsDBNull(3)) return new(id, fingerprint, HostOutcome.Unknown);
        var outcome = (HostOutcome)row.GetInt32(2);
        return Enum.IsDefined(outcome) && outcome != HostOutcome.Unknown
            ? new(id, fingerprint, outcome, Recorded: true)
            : new(id, fingerprint, HostOutcome.Unknown);
    }

    internal HostResult FinishHostStep(PeerIdentity controller, Guid id, string fingerprint, HostOutcome outcome)
    {
        using var db = Open();
        using var sql = db.CreateCommand();
        sql.CommandText = """
            UPDATE GameHostSteps SET Outcome=$result, FinishedMs=$now
            WHERE World=$world AND OperationId=$id AND Controller=$controller AND Digest=$digest AND Outcome IS NULL
            """;
        sql.Parameters.AddWithValue("$world", controller.Scope.World);
        sql.Parameters.AddWithValue("$id", id);
        sql.Parameters.AddWithValue("$controller", controller.Id);
        sql.Parameters.AddWithValue("$digest", fingerprint);
        sql.Parameters.AddWithValue("$result", (int)outcome);
        sql.Parameters.AddWithValue("$now", _clock.GetUtcNow().ToUnixTimeMilliseconds());
        return sql.ExecuteNonQuery() == 1 && outcome != HostOutcome.Unknown
            ? new(id, fingerprint, outcome, Recorded: true)
            : new(id, fingerprint, HostOutcome.Unknown);
    }
}
