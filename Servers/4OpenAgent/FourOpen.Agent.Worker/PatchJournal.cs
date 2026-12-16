using FourOpen.Agent.Contracts;
using Microsoft.Data.Sqlite;

namespace FourOpen.Agent.Worker;

// Each statement commits independently. No SQLite lock is held while the observer runs.
internal sealed partial class PatchJournal
{
    private readonly string _connection;
    private readonly string _environment;
    private readonly Guid _node;
    private readonly TimeProvider _clock;
    internal Guid Id { get; }

    internal PatchJournal(string directory, string environment, Guid node, TimeProvider clock, bool createIfMissing = true)
    {
        if (!Path.IsPathFullyQualified(directory) || node == Guid.Empty || string.IsNullOrWhiteSpace(environment))
            throw new InvalidOperationException("Set an absolute agent journal directory and node identity.");
        if (createIfMissing)
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        _clock = clock;
        _environment = environment;
        _node = node;
        _directory = directory;
        var path = Path.Combine(directory, "steps.db");
        var exists = File.Exists(path);
        CheckPath();
        var options = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false,
            DefaultTimeout = 2, Mode = exists || !createIfMissing ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate };
        using var db = new SqliteConnection(options.ToString());
        db.Open();
        if (!exists && createIfMissing)
        {
            using var create = db.CreateCommand();
            create.CommandText = """
                PRAGMA synchronous=FULL;
                BEGIN IMMEDIATE;
                CREATE TABLE Owner (Id INTEGER PRIMARY KEY CHECK(Id=1), Environment TEXT NOT NULL,
                    Node TEXT NOT NULL, Journal TEXT NOT NULL);
                INSERT INTO Owner VALUES(1, $environment, $node, $journal);
                CREATE TABLE Steps (StepId TEXT PRIMARY KEY, OperationId TEXT NOT NULL, Digest TEXT NOT NULL,
                    StartedMs INTEGER NOT NULL, FinishedMs INTEGER, State INTEGER, Instance TEXT);
                COMMIT;
                """;
            create.Parameters.AddWithValue("$environment", environment);
            create.Parameters.AddWithValue("$node", node);
            create.Parameters.AddWithValue("$journal", Guid.NewGuid());
            create.ExecuteNonQuery();
        }
        Id = Owner(db);
        options.Mode = SqliteOpenMode.ReadWrite;
        _connection = options.ToString();
    }

    private readonly string _directory;

    private void CheckPath()
    {
        if (File.GetAttributes(_directory).HasFlag(FileAttributes.ReparsePoint) ||
            !OperatingSystem.IsWindows() && ((int)File.GetUnixFileMode(_directory) & 63) != 0)
            throw new IOException("The journal requires a private directory.");
        if (new FileInfo(Path.Combine(_directory, "steps.db")).LinkTarget != null)
            throw new IOException("Invalid journal path.");
    }

    private Guid Owner(SqliteConnection db)
    {
        using var check = db.CreateCommand();
        check.CommandText = "SELECT Journal FROM Owner WHERE Id=1 AND Environment=$env AND Node=$node";
        check.Parameters.AddWithValue("$env", _environment);
        check.Parameters.AddWithValue("$node", _node);
        if (check.ExecuteScalar() is not string value || !Guid.TryParse(value, out var id) || id == Guid.Empty)
            throw new InvalidDataException("Mismatched journal identity.");
        return id;
    }

    private SqliteConnection Open()
    {
        CheckPath();
        var db = new SqliteConnection(_connection);
        try
        {
            db.Open();
            using var configure = db.CreateCommand();
            configure.CommandText = "PRAGMA synchronous=FULL";
            configure.ExecuteNonQuery();
            if (Owner(db) != Id) throw new InvalidDataException("Agent journal changed.");
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    // Check the existing volume without creating a database or recording periodic telemetry.
    internal JournalHealth Health()
    {
        try
        {
            using var db = Open();
            using var check = db.CreateCommand();
            check.CommandText = "SELECT StepId, Digest, FinishedMs, State, Instance FROM Steps LIMIT 1";
            check.ExecuteScalar();
            return JournalHealth.Readable;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return JournalHealth.Unavailable;
        }
    }

    internal async Task<StepReply> Handle(AgentSession session, StepRequest request,
        Func<CancellationToken, Task<ServiceReading>>? observe, CancellationToken token)
    {
        if (request?.Step is not { } step || request.ServerEpoch != session.ServerEpoch ||
            request.SessionId != session.SessionId || step.BindingRevision != session.BindingRevision ||
            step.ServiceId != AgentProtocol.Patch || step.EnvironmentId != _environment || step.NodeId != _node ||
            step.JournalId != Id || step.StepId == Guid.Empty || step.OperationId == Guid.Empty)
            throw new InvalidDataException("Invalid Patch probe.");
        token.ThrowIfCancellationRequested();
        var digest = step.Fingerprint();
        using var db = Open();
        using var begin = db.CreateCommand();
        begin.Parameters.AddWithValue("$step", step.StepId);
        if (observe != null && _clock.GetUtcNow().ToUnixTimeMilliseconds() < step.StartByUtcMs)
        {
            begin.CommandText = """
                INSERT INTO Steps(StepId,OperationId,Digest,StartedMs) VALUES($step,$operation,$digest,$now)
                ON CONFLICT(StepId) DO NOTHING
                """;
            begin.Parameters.AddWithValue("$operation", step.OperationId);
            begin.Parameters.AddWithValue("$digest", digest);
            begin.Parameters.AddWithValue("$now", _clock.GetUtcNow().ToUnixTimeMilliseconds());
            if (begin.ExecuteNonQuery() == 1)
            {
                token.ThrowIfCancellationRequested();
                if (_clock.GetUtcNow().ToUnixTimeMilliseconds() >= step.StartByUtcMs)
                    return new(request, StepOutcome.Unknown);
                var sample = await observe(token);
                if (sample.ServiceId != AgentProtocol.Patch || !Enum.IsDefined(sample.State) ||
                    (sample.State == ObservedState.Unknown ? sample.InstanceIdentity != null :
                        sample.InstanceIdentity.GetValueOrDefault() == Guid.Empty))
                    throw new InvalidDataException("Invalid Patch reading.");
                using var finish = db.CreateCommand();
                finish.CommandText = """
                    UPDATE Steps SET FinishedMs=$now, State=$state, Instance=$instance
                    WHERE StepId=$step AND Digest=$digest AND FinishedMs IS NULL
                    """;
                finish.Parameters.AddWithValue("$step", step.StepId);
                finish.Parameters.AddWithValue("$digest", digest);
                finish.Parameters.AddWithValue("$now", _clock.GetUtcNow().ToUnixTimeMilliseconds());
                finish.Parameters.AddWithValue("$state", (int)sample.State);
                finish.Parameters.AddWithValue("$instance", (object?)sample.InstanceIdentity ?? DBNull.Value);
                if (finish.ExecuteNonQuery() != 1) throw new InvalidDataException("Lost probe record.");
            }
        }

        using var read = db.CreateCommand();
        read.CommandText = "SELECT Digest, FinishedMs, State, Instance FROM Steps WHERE StepId=$step";
        read.Parameters.AddWithValue("$step", step.StepId);
        using var row = read.ExecuteReader();
        if (!row.Read()) return new(request, observe == null ? StepOutcome.Missing : StepOutcome.Expired);
        if (row.GetString(0) != digest) return new(request, StepOutcome.Conflict);
        if (row.IsDBNull(1)) return new(request, StepOutcome.Unknown);
        var state = (ObservedState)row.GetInt32(2);
        return new(request, state == ObservedState.Unknown ? StepOutcome.Unavailable : StepOutcome.Observed,
            state, row.IsDBNull(3) ? null : row.GetGuid(3));
    }
}
