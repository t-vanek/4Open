using FourOpen.Agent.Contracts;
using FourOpen.Containers;
using System.Net;

namespace FourOpen.Agent.Worker;

internal sealed partial class PatchJournal
{
    // Commit the intent before any external effect. A crash in between is never permission to replay.
    internal async Task<ProcessReply> Control(AgentSession session, ProcessRequest request,
        Func<ProcessStep, CancellationToken, Task<(ProcessOutcome Outcome, Guid? Identity)>>? execute,
        CancellationToken token)
    {
        if (request?.Step is not { } step || !session.AllowProcessControl ||
            request.ServerEpoch != session.ServerEpoch || request.SessionId != session.SessionId ||
            step.BindingRevision != session.BindingRevision || step.NodeId != _node ||
            step.EnvironmentId != _environment || step.JournalId != Id ||
            session.Registration is not { } registry || registry.InstanceId != _node ||
            registry.EnvironmentId != _environment || registry.Revision != step.InventoryRevision ||
            step.StepId == Guid.Empty || step.OperationId == Guid.Empty || step.RegisteredId == Guid.Empty ||
            step.ProcessIdentity == Guid.Empty || !Enum.IsDefined(step.Action) ||
            ContainerWire.ObserverService(step.Address) == null ||
            session.Assignments?.SingleOrDefault(a => a.Address == step.Address)?.Id != step.RegisteredId)
            throw new InvalidDataException("Invalid agent process request.");

        token.ThrowIfCancellationRequested();
        var digest = step.Fingerprint();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS ProcessSteps (
                StepId TEXT PRIMARY KEY, OperationId TEXT NOT NULL UNIQUE, Digest TEXT NOT NULL,
                StartedMs INTEGER NOT NULL, FinishedMs INTEGER, Outcome INTEGER, Identity TEXT);
            """;
        command.ExecuteNonQuery();
        command.Parameters.AddWithValue("$step", step.StepId);
        command.Parameters.AddWithValue("$operation", step.OperationId);
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (execute != null && step.StartByUtcMs > now && step.StartByUtcMs <= now + 30000)
        {
            command.CommandText = """
                INSERT INTO ProcessSteps(StepId,OperationId,Digest,StartedMs)
                VALUES($step,$operation,$digest,$now) ON CONFLICT DO NOTHING
                """;
            command.Parameters.AddWithValue("$digest", digest);
            command.Parameters.AddWithValue("$now", now);
            if (command.ExecuteNonQuery() == 1)
            {
                token.ThrowIfCancellationRequested();
                (ProcessOutcome outcome, Guid? identity) = (ProcessOutcome.Expired, null);
                if (_clock.GetUtcNow().ToUnixTimeMilliseconds() < step.StartByUtcMs)
                {
                    try { (outcome, identity) = await execute(step, token); }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                    {
                        outcome = ProcessOutcome.Unknown;
                    }
                }
                if (outcome == ProcessOutcome.Applied &&
                    (identity.GetValueOrDefault() == Guid.Empty || identity == step.ProcessIdentity))
                    outcome = ProcessOutcome.Unknown;
                command.CommandText = """
                    UPDATE ProcessSteps SET FinishedMs=$end, Outcome=$outcome, Identity=$identity
                    WHERE StepId=$step AND Digest=$digest AND FinishedMs IS NULL
                    """;
                command.Parameters.AddWithValue("$end", _clock.GetUtcNow().ToUnixTimeMilliseconds());
                command.Parameters.AddWithValue("$outcome", (int)outcome);
                command.Parameters.AddWithValue("$identity", (object?)identity ?? DBNull.Value);
                if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("Lost process record.");
            }
        }
        command.CommandText = "SELECT Digest, FinishedMs, Outcome, Identity FROM ProcessSteps WHERE StepId=$step OR OperationId=$operation";
        using var result = command.ExecuteReader();
        if (!result.Read()) return new(request, execute == null ? ProcessOutcome.Missing : ProcessOutcome.Expired);
        if (result.GetString(0) != digest) return new(request, ProcessOutcome.Conflict);
        if (result.IsDBNull(1)) return new(request, ProcessOutcome.InProgress);
        return new(request, (ProcessOutcome)result.GetInt32(2), result.IsDBNull(3) ? null : result.GetGuid(3));
    }
}

internal sealed class ProcessControl(PatchMonitor monitor, HttpClient helper, TimeProvider clock)
{
    internal async Task<(ProcessOutcome, Guid?)> Execute(ProcessStep step, CancellationToken token)
    {
        var before = await monitor.Read(step.Address, token);
        if (before.InstanceIdentity != step.ProcessIdentity ||
            before.State != (step.Action == ProcessAction.Start ? ObservedState.Stopped : ObservedState.Running))
            return (ProcessOutcome.Rejected, null);
        if (clock.GetUtcNow().ToUnixTimeMilliseconds() >= step.StartByUtcMs) return (ProcessOutcome.Expired, null);
        var path = FormattableString.Invariant($"assigned/{step.Address}/{step.Action}/{step.ProcessIdentity:D}/{step.StartByUtcMs}");
        using var response = await helper.PostAsync(path, null, token);
        if (response.StatusCode == HttpStatusCode.Conflict) return (ProcessOutcome.Rejected, null);
        if (response.StatusCode != HttpStatusCode.NoContent) return (ProcessOutcome.Unknown, null);
        var after = await monitor.Read(step.Address, token);
        return after.State == (step.Action == ProcessAction.Stop ? ObservedState.Stopped : ObservedState.Running) &&
               after.InstanceIdentity is Guid id && id != step.ProcessIdentity && id != Guid.Empty
            ? (ProcessOutcome.Applied, id) : (ProcessOutcome.Unknown, null);
    }
}
