using FourOpen.Communication;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.SignalR;
using System.Text.Json;

namespace FourOpen.Orchestrator.Host.Infrastructure;

internal sealed record Verification(string Name, string Container, string Monitor, string? Registration,
    long? Generation = null, uint? Players = null);
internal sealed record Change(string Action, Target Target, string Digest, string? ExpectedId, string? ExpectedGeneration,
    string? Image = null, Target? Restore = null, bool Prepared = false);
internal sealed record Preview(string Hash, DateTimeOffset Until, long Revision, Change[] Changes, string Mode, string Environment, string Instance,
    string Maintenance, string? Transition)
{
    internal Change[] Steps()
    {
        if (Mode == "Observe") return [];
        var prepare = Changes.Where(c => c.Prepared).Select(c => c with { Action = "Prepare", Prepared = false });
        return [.. prepare, .. Changes];
    }
}
internal sealed record Deployment(long Revision, Guid OperationId, Operator Actor, string Hash, string Yaml,
    Target[] Desired, Change[] Changes, int Cursor = 0, ActionStep? Issued = null, string Status = "Pending",
    StepResult? Last = null, bool Automatic = false, bool AutoRestart = false, DateTimeOffset? PendingUntil = null,
    string Maintenance = "Off", bool OpeningLogin = false, bool Closing = false);

// One writer per instance. The journal stores the exact granted action BEFORE returning it to a node.
internal sealed partial class Fleet : IDisposable
{
    private sealed record Peer(Handshake Hello, Guid Id, string Connection, string Pin)
    {
        public Inventory? Frame;
        public long Sequence;
        public DateTimeOffset Last;
    }

    private readonly Dictionary<string, Peer> _peers = [];
    private readonly Dictionary<string, string> _pins;
    private readonly RevokedPins? _revocations;
    private readonly Catalog _catalog;
    private readonly SqliteConnection _db;
    private readonly FileStream _lease;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private Deployment? _head;
    private readonly Dictionary<Guid, (Preview Plan, string Yaml, string? Restart)> _plans = [];
    private DateTimeOffset Now => _clock.GetUtcNow();
    private long Revision => _head?.Revision ?? 0;
    private bool Trusted(Peer p) => _revocations?.Allows(p.Pin) != false;
    private bool Fresh(Peer p) => Trusted(p) && p.Frame != null && Now - p.Last < TimeSpan.FromSeconds(10);
    private bool Busy => _head?.Status is "Pending" or "Issued" or "Unknown";

    internal Fleet(string directory, Catalog catalog, Dictionary<string,string> pins, TimeProvider clock,
        string? revokedPinsFile = null)
    {
        _catalog = catalog;
        _clock = clock;
        _pins = new(pins, StringComparer.Ordinal);
        if (pins.Count == 0 || pins.Values.Distinct().Count() != pins.Count ||
            pins.Any(p => !Names.Valid(p.Key) || p.Value.Length != 64 || !p.Value.All(char.IsAsciiHexDigitUpper)))
            throw new InvalidDataException("Expected unique uppercase SHA256 node pins");
        if (revokedPinsFile != null) _revocations = new(revokedPinsFile, _pins.Values);
        Directory.CreateDirectory(directory);
        _lease = File.Open(Path.Combine(directory, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory, "fleet.db"), Pooling = false }.ToString());
        _db.Open();
        using var c = _db.CreateCommand();
        c.CommandText = """
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS Events(Id INTEGER PRIMARY KEY, Revision INTEGER, At TEXT, Actor TEXT, Payload TEXT);
            CREATE INDEX IF NOT EXISTS revisions ON Events(Revision, Id);
            CREATE INDEX IF NOT EXISTS operations ON Events(json_extract(Payload,'$.OperationId'),Id);
            CREATE TABLE IF NOT EXISTS Nodes(Name TEXT PRIMARY KEY, Journal TEXT UNIQUE);
            SELECT Payload FROM Events ORDER BY Id DESC LIMIT 1;
            """;
        if (c.ExecuteScalar() is string json)
        {
            _head = JsonSerializer.Deserialize<Deployment>(json) ?? throw new InvalidDataException();
            Manifest.Read(_head.Yaml).Resolve(catalog);
        }
    }

    public void Dispose() { _db.Dispose(); _lease.Dispose(); }

    private Deployment Save(Deployment job, Guid? actor = null)
    {
        if (job.Status == "Pending") job = job with { PendingUntil = Now.AddMinutes(5) };
        using var c = _db.CreateCommand();
        c.CommandText = "INSERT INTO Events(Revision,At,Actor,Payload) VALUES($r,$t,$a,$p)";
        c.Parameters.AddWithValue("$r", job.Revision);
        c.Parameters.AddWithValue("$t", Now);
        c.Parameters.AddWithValue("$a", actor ?? job.Actor.Id);
        c.Parameters.AddWithValue("$p", JsonSerializer.Serialize(job));
        c.ExecuteNonQuery();
        return _head = job;
    }

    private void ExpirePending()
    {
        if (_head is { Status: "Pending", PendingUntil: { } limit } job && Now >= limit)
            Save(job with { Status = "Expired" });
    }

    internal bool Approved(string pin)
    {
        if (_revocations == null) return _pins.ContainsValue(pin);
        lock (_gate)
        {
            _revocations.Refresh();
            return _revocations.Allows(pin);
        }
    }

    private void CheckPeer(Peer peer)
    {
        _revocations?.Refresh();
        if (!Trusted(peer)) throw new HubException("AgentDenied");
    }

    internal Session Open(Handshake hello, string connection, string pin)
    {
        lock (_gate)
        {
            if (hello is not { Version: 2 } || hello.Environment != _catalog.Environment || hello.Instance != _catalog.Instance ||
                !Names.Valid(hello.Node) || _pins.GetValueOrDefault(hello.Node) != pin || !Approved(pin) ||
                hello.Boot == Guid.Empty || hello.Journal == Guid.Empty ||
                _peers.Values.Any(p => p.Connection == connection))
                throw new HubException("AgentDenied");
            using var c = _db.CreateCommand();
            c.CommandText = """
                INSERT OR IGNORE INTO Nodes(Name,Journal) VALUES($name,$journal);
                SELECT Journal FROM Nodes WHERE Name=$name AND Journal=$journal;
                """;
            c.Parameters.AddWithValue("$name", hello.Node);
            c.Parameters.AddWithValue("$journal", hello.Journal);
            if (c.ExecuteScalar() == null) throw new HubException("JournalMismatch");
            var peer = new Peer(hello, Guid.NewGuid(), connection, pin);
            _peers[hello.Node] = peer;
            return new(peer.Id, 2000, 10000);
        }
    }

    internal void Close(string connection)
    {
        lock (_gate)
        {
            var peer = _peers.Values.FirstOrDefault(p => p.Connection == connection);
            if (peer != null) _peers.Remove(peer.Hello.Node);
        }
    }

    private Verification Verify(Target target)
    {
        Reading? Sample(Target t) => _peers.TryGetValue(t.Node, out var peer) && Fresh(peer)
            ? peer.Frame!.Services.SingleOrDefault(r => r.Name == t.Name) : null;
        bool Matches(Target t, Reading r)
        {
            var package = _catalog.Resolve(t);
            return r.Managed && r.Digest == t.Digest(package) && r.Image == package.Image;
        }
        var actual = Sample(target);
        var status = !_peers.TryGetValue(target.Node, out var owner) || !Fresh(owner) ? "Unknown" :
            actual == null ? "Missing" : !Matches(target, actual) ? "Drift" :
            actual.Running != (target.State == "Running") ? "StateMismatch" :
            !actual.Running ? "Stopped" : actual.Health ?? "Running";
        var monitor = actual?.Metrics == null ? "Unverified" : "Responding";
        if (target.Type != "Map" || target.State != "Running")
            return new(target.Name, status, monitor, null, Players: actual?.Metrics?.Players);
        var world = _head!.Desired.Single(w => w.Type == "World" && w.Group == target.Group);
        var source = Sample(world);
        if (status is not ("Running" or "healthy") ||
            source is not { Running: true, Metrics.Maps: { } maps } || !Matches(world, source))
            return new(target.Name, status, monitor, "Unverified");
        var entry = maps.SingleOrDefault(m => m.ServerId == target.Number);
        if (entry == null) return new(target.Name, status, monitor, "Missing");
        // World exports its registration generation, not a Docker ID. Do not equate these identities.
        var channels = target.Channels.Length == 0 ? new byte[] { 1 } : target.Channels;
        var match = channels.Order().SequenceEqual(entry.Channels.Order());
        return new(target.Name, status, monitor, match ? "ChannelsReported" : "ChannelMismatch", entry.Generation, entry.Players);
    }

    private static bool ValidRegistrations(MapRegistration[]? maps) => maps == null ||
        maps.Length <= 255 && maps.All(m => m is { Generation: > 0, ServerId: > 0, Channels.Length: <= 256 } &&
            m.Channels.Distinct().Count() == m.Channels.Length) &&
        maps.DistinctBy(m => m.ServerId).Count() == maps.Length && maps.DistinctBy(m => m.Generation).Count() == maps.Length;

    internal object Status()
    {
        lock (_gate)
        {
            _revocations?.Refresh();
            ExpirePending();
            return new
            {
                _catalog.Environment, _catalog.Instance, Revision, Maintenance, _head?.OperationId, _head?.Status, _head?.Cursor,
                _head?.Changes, _head?.Desired, _head?.Last, _head?.PendingUntil,
                CurrentStep = _head?.Changes.ElementAtOrDefault(_head.Cursor),
                StepCount = _head?.Changes.Length ?? 0,
                Verification = _head?.Desired.Select(Verify).ToArray() ?? [],
                Nodes = _pins.Keys.Select(n =>
                {
                    var p = _peers.TryGetValue(n, out var peer) && Trusted(peer) ? peer : null;
                    return new { Name = n, Online = p != null && Fresh(p), p?.Last, p?.Frame?.Services };
                }).ToArray()
            };
        }
    }

    internal object? Operation(Guid id)
    {
        lock (_gate)
        {
            ExpirePending();
            using var c = _db.CreateCommand();
            c.CommandText = "SELECT Payload FROM Events WHERE json_extract(Payload,'$.OperationId')=$id ORDER BY Id DESC LIMIT 1";
            c.Parameters.AddWithValue("$id", id.ToString("D"));
            if (c.ExecuteScalar() is not string json) return null;
            var j = JsonSerializer.Deserialize<Deployment>(json)!;
            return new
            {
                j.OperationId, j.Revision, j.Maintenance, j.Status, j.Cursor, StepCount = j.Changes.Length,
                CurrentStep = j.Changes.ElementAtOrDefault(j.Cursor), j.Last, j.Issued?.Deadline,
                Overdue = j.Issued is { } step && Now >= step.Deadline.AddMinutes(1)
            };
        }
    }

    internal object History()
    {
        lock (_gate)
        {
            using var c = _db.CreateCommand();
            c.CommandText = "SELECT At,Actor,Payload FROM Events ORDER BY Id DESC LIMIT 100";
            using var rows = c.ExecuteReader();
            List<object> history = [];
            while (rows.Read())
            {
                var j = JsonSerializer.Deserialize<Deployment>(rows.GetString(2))!;
                history.Add(new { At = rows.GetString(0), Actor = rows.GetString(1), j.Revision, j.OperationId,
                    j.Maintenance, j.Status, j.Cursor, j.Issued, j.Last, j.Hash, j.Automatic });
            }
            return history;
        }
    }

    internal string Export(long? revision, bool edit = false)
    {
        lock (_gate)
        {
            if (edit && revision == null && _head == null)
            {
                var set = _catalog.Sets.Keys.Order().FirstOrDefault();
                if (!Names.Valid(set) || !Names.Valid(_catalog.Instance) || !Names.Valid(_catalog.Environment) ||
                    !Names.Valid(_catalog.ConnectionRef)) throw new InvalidDataException("Check the signed catalog");
                return $$"""
                    apiVersion: 4open.io/v1
                    kind: GameInstance
                    metadata:
                      name: {{_catalog.Instance}}
                      environment: {{_catalog.Environment}}
                      baseRevision: 0
                    spec:
                      packageSet: {{set}}
                      database:
                        connectionRef: {{_catalog.ConnectionRef}}
                      reconciliation:
                        mode: Assisted
                      # Replace [] with approved services from the catalog.
                      services: []
                      groups: []
                    """;
            }
            using var c = _db.CreateCommand();
            c.CommandText = "SELECT Payload FROM Events WHERE Revision=$r ORDER BY Id DESC LIMIT 1";
            c.Parameters.AddWithValue("$r", revision ?? Revision);
            if (c.ExecuteScalar() is not string json) throw new InvalidDataException("Unknown revision");
            var yaml = JsonSerializer.Deserialize<Deployment>(json)!.Yaml;
            return edit ? Manifest.Editable(yaml, Revision) : Manifest.Read(yaml).Export(Revision);
        }
    }

    private Peer Require(string node)
    {
        if (!_peers.TryGetValue(node, out var p) || !Fresh(p)) throw new InvalidDataException("Node unavailable: " + node);
        return p;
    }

    private (Preview Plan, Target[] Desired) Calculate(Operator actor, string yaml, string? restart, DateTimeOffset until, string? transition)
    {
        _revocations?.Refresh();
        ExpirePending();
        var manifest = Manifest.Read(yaml);
        if (Busy || manifest.Metadata.BaseRevision != Revision) throw new InvalidDataException("Busy or stale revision");
        if (transition != null && (restart != null || yaml != Export(null, true)))
            throw new InvalidDataException("Maintenance requires the current YAML");
        var desired = EffectiveTargets(manifest, transition);
        // Preserve uncompleted removals so a failed multi-node deployment cannot orphan a container.
        var previous = _head == null ? [] : _head.Desired.Concat(_head.Changes.Skip(_head.Cursor)
            .Where(c => c.Action == "Remove").Select(c => c.Target)).DistinctBy(t => t.Name).ToArray();
        var targets = desired.Concat(previous.Where(old => desired.All(t => t.Name != old.Name))).ToArray();
        List<Change> changes = [];
        var snapshots = targets.Select(t => t.Node).Distinct().Select(n => Require(n).Frame!)
            .Select(f => new { f.Node, f.Session, Entries = f.Services.OrderBy(s => s.Name).Select(s => s with { Metrics = null }).ToArray() }).ToArray();
        foreach (var t in targets)
        {
            var old = previous.FirstOrDefault(x => x.Name == t.Name);
            if (old != null && (old.Node != t.Node || old.Type != t.Type))
                throw new InvalidDataException("Remove the old placement first");
            var package = _catalog.Resolve(t);
            var digest = t.Digest(package);
            var current = Require(t.Node).Frame!.Services.SingleOrDefault(r => r.Name == t.Name);
            if (current != null && (!current.Managed || old == null) ||
                snapshots.Any(f => f.Node != t.Node && f.Entries.Any(s => s.Name == t.Name)))
                throw new InvalidDataException("Unclaimed or conflicting service: " + t.Name);
            string? action = !desired.Contains(t) ? current == null ? null : "Remove" :
                current == null ? "Create" :
                current.Digest != digest || current.Image != package.Image ? "Replace" :
                current.Running != (t.State == "Running") ? current.Running ? "Stop" : "Start" :
                restart == t.Name && current.Running ? "Restart" : null;
            if (action == null) continue;
            if (t.Type == "Map" && current is { Running: true } && (transition != null || current.MapShutdown != null))
            {
                if (action != "Stop" || transition != "On" || current.MapShutdown != "Ready")
                    throw new InvalidDataException("Use maintenance on with a save-queue-v1 Map before changes: " + t.Name);
                action = "Drain";
            }
            Target? restore = null;
            if (action == "Replace" && old != null)
            {
                var before = _catalog.Resolve(old);
                if (before.DataSchema != package.DataSchema)
                    throw new InvalidDataException("A data schema change requires a separate migration: " + t.Name);
                if (_catalog.CanRestore(t, old, current)) restore = old;
            }
            changes.Add(new(action, t, digest, current?.Id, current?.Generation, package.Image, restore));
        }
        if (transition != null) CheckTransition(transition, desired, changes);
        if (changes.Any(c => c.Target.Type == "World" && c.Action is "Replace" or "Restart" &&
            previous.Any(t => t.Type == "Map" && t.Group == c.Target.Group &&
                Require(t.Node).Frame!.Services.Any(r => r.Name == t.Name && r.Running))))
            throw new InvalidDataException("Stop dependent Maps before updating World");
        if (restart != null && (changes.Count != 1 || changes[0].Action != "Restart"))
            throw new InvalidDataException("Reconcile before restart");
        // For disruptive plans, verify every incoming image on its destination before the first outage.
        if (manifest.Spec.Reconciliation.Mode != "Observe" &&
            changes.Any(c => c.Action is "Replace" or "Stop" or "Remove"))
            for (int i = 0; i < changes.Count; i++)
                if (changes[i].Action is "Create" or "Replace") changes[i] = changes[i] with { Prepared = true };
        var ordered = changes.OrderBy(c => c.Action is "Remove" or "Stop" or "Drain"
            ? c.Target.Type switch { "Login" => -1, "Map" => 0, _ => 1 } :
            c.Target.Type switch { "World" => 3, "Map" => 4, _ => 2 }).ToArray();
        var hash = Names.Hash(new { actor.Id, actor.Stamp, yaml, Revision, restart, transition, Maintenance, until, snapshots, ordered });
        return (new(hash, until, Revision, ordered, manifest.Spec.Reconciliation.Mode, _catalog.Environment, _catalog.Instance,
            transition ?? Maintenance, transition), desired);
    }

    internal Preview Plan(Operator actor, string yaml, string? restart = null, string? transition = null)
    {
        lock (_gate)
        {
            var preview = Calculate(actor, yaml, restart, Now.AddMinutes(2), transition).Plan;
            _plans[actor.Id] = (preview, yaml, restart);
            return preview;
        }
    }

    internal Guid Apply(Operator actor, string hash, bool automation)
    {
        lock (_gate)
        {
            if (_head is { } existing && existing.Hash == hash && existing.Actor == actor) return existing.OperationId;
            if (!_plans.TryGetValue(actor.Id, out var pending) || pending.Plan.Until <= Now || pending.Plan.Hash != hash)
                throw new InvalidDataException("Confirmation expired or invalid");
            var (plan, desired) = Calculate(actor, pending.Yaml, pending.Restart, pending.Plan.Until, pending.Plan.Transition);
            if (hash != plan.Hash) throw new InvalidDataException("Inventory changed");
            var manifest = Manifest.Read(pending.Yaml);
            var mode = manifest.Spec.Reconciliation.Mode;
            if (mode == "Automatic" && !automation || mode == "Observe" && (pending.Restart != null || plan.Changes.Any(c => c.Action == "Remove")))
                throw new InvalidDataException("Reconciliation policy denied");
            _plans.Remove(actor.Id);
            if (plan.Transition == null && _head is { Status: "Succeeded", Automatic: false } && plan.Changes.Length == 0 &&
                (Export(null, true) == pending.Yaml || Export(null) == pending.Yaml))
                return _head.OperationId;
            var actions = plan.Steps();
            var opening = plan.Transition == "Off" && actions.Length > 0;
            return Save(new(Revision + 1, Guid.NewGuid(), actor, hash, pending.Yaml, desired, actions,
                Status: actions.Length == 0 ? "Succeeded" : "Pending",
                AutoRestart: plan.Maintenance == "Off" && mode == "Automatic" && manifest.Spec.Reconciliation.StoppedService == "Restart",
                Maintenance: opening ? "Warmup" : plan.Maintenance, OpeningLogin: opening,
                Closing: plan.Transition == "On" && actions.Length > 0)).OperationId;
        }
    }


    private bool ReadyForCutover(Deployment job)
    {
        // A successful pull on a node which subsequently disappeared is not evidence that it is ready.
        if (job.Cursor == 0 ? !job.Closing :
            job.Changes[job.Cursor - 1].Action != "Prepare" || job.Changes[job.Cursor].Action == "Prepare") return true;
        foreach (var c in job.Changes.Skip(job.Cursor))
        {
            if (!_peers.TryGetValue(c.Target.Node, out var owner) || !Fresh(owner)) return false;
            var r = owner.Frame!.Services.SingleOrDefault(x => x.Name == c.Target.Name);
            if (c.Action == "Drain" && r is not { MapShutdown: "Ready", Running: true } ||
                r?.Id != c.ExpectedId || r?.Generation != c.ExpectedGeneration || r?.Managed == false ||
                c.Digest != c.Target.Digest(_catalog.Resolve(c.Target)))
            {
                Save(job with { Status = "Stale" });
                return false;
            }
        }
        return true;
    }

    internal async Task<Work?> Report(string connection, Inventory frame, Func<Operator,bool,Task<bool>> authorized)
    {
        Deployment job;
        lock (_gate)
        {
            if (frame is not { Services.Length: <= 256 } || !_peers.TryGetValue(frame.Node, out var peer) ||
                peer.Connection != connection || peer.Hello.Boot != frame.Boot || peer.Hello.Journal != frame.Journal ||
                peer.Id != frame.Session || frame.Sequence <= peer.Sequence ||
                frame.Services.Any(r => r == null ||
                    r.MapShutdown is not (null or "Ready" or "Idle" or "Saved" or "Unconfirmed") ||
                    r.MapShutdown is "Idle" or "Saved" && r.Running || r.MapShutdown == "Ready" && !r.Running ||
                    !ValidRegistrations(r.Metrics?.Maps) || !Names.Valid(r.Name) || string.IsNullOrEmpty(r.Id) || string.IsNullOrEmpty(r.Generation)) ||
                frame.Services.DistinctBy(r => r.Name).Count() != frame.Services.Length) throw new HubException("InvalidFrame");
            CheckPeer(peer);
            peer.Sequence = frame.Sequence;
            peer.Frame = frame;
            peer.Last = Now;
            ExpirePending();
            if (_head is not { } latest) return null;
            if (latest.Status == "Succeeded" && !latest.Automatic) Recover(latest, frame);
            if (_head.Status == "Issued" && _head.Issued is { } issued)
            {
                CheckPeer(peer);
                return issued.Target.Node == frame.Node ? new(issued, true) : null;
            }
            if (_head.Status != "Pending" || _head.Changes[_head.Cursor].Target.Node != frame.Node) return null;
            job = _head;
        }
        var allowed = await authorized(job.Actor, job.Automatic);
        lock (_gate)
        {
            _revocations?.Refresh();
            var remaining = _revocations?.Remaining;
            ExpirePending();
            if (!ReferenceEquals(_head, job) || !_peers.TryGetValue(frame.Node, out var peer) || peer.Frame != frame || !Fresh(peer)) return null;
            var change = job.Changes[job.Cursor];
            var current = frame.Services.SingleOrDefault(r => r.Name == change.Target.Name);
            if (!allowed || change.Action == "Drain" && current is not { MapShutdown: "Ready", Running: true } ||
                current?.Id != change.ExpectedId || current?.Generation != change.ExpectedGeneration ||
                current?.Managed == false || change.Digest != change.Target.Digest(_catalog.Resolve(change.Target)))
            {
                Save(job with { Status = allowed ? "Stale" : "Denied" });
                return null;
            }
            if (!ReadyForCutover(job) || !MaintenanceReady(job, change)) return null;
            if (change.Target is { Type: "Map", State: "Running" } && change.Action is not ("Remove" or "Prepare"))
            {
                var world = job.Desired.Single(t => t.Group == change.Target.Group && t.Type == "World");
                if (!_peers.TryGetValue(world.Node, out var owner) || !Fresh(owner) ||
                    !owner.Frame!.Services.Any(s => s.Name == world.Name && s.Managed && s.Running &&
                    s.Image == _catalog.Resolve(world).Image && s.Digest == world.Digest(_catalog.Resolve(world)) && s.Health is null or "healthy")) return null;
            }
            var step = new ActionStep(job.OperationId, Guid.NewGuid(), job.Revision, change.Action, change.Target,
                change.Digest, current?.Id, current?.Generation, Now.AddMinutes(4), change.Restore, change.Prepared);
            // A dependency may have lost approval during the checks, or while committing the grant.
            // Never resend an uncertain grant as a new command.
            bool StillAuthorized()
            {
                _revocations?.Refresh();
                return Trusted(peer) && _revocations?.Remaining == remaining;
            }
            if (!StillAuthorized()) return null;
            Save(job with { Status = "Issued", Issued = step });
            return StillAuthorized() ? new(step, false) : null;
        }
    }

    private void Recover(Deployment latest, Inventory frame)
    {
        if (!latest.AutoRestart) return;
        foreach (var t in latest.Desired.Where(t => t.Node == frame.Node && t.State == "Running"))
        {
            var r = frame.Services.SingleOrDefault(s => s.Name == t.Name);
            var p = _catalog.Resolve(t);
            if (r is not { Managed: true, Running: false } || r.Digest != t.Digest(p) || r.Image != p.Image) continue;
            // At most one autonomous repair per explicit approval. Avoid restart loops.
            Save(new(Revision, Guid.NewGuid(), latest.Actor, latest.Hash, latest.Yaml, latest.Desired,
                [new("Start", t, r.Digest, r.Id, r.Generation)], Automatic: true));
            return;
        }
    }

    internal void Complete(string connection, StepResult r)
    {
        lock (_gate)
        {
            if (_head is not { Status: "Issued", Issued: { } step } job ||
                !_peers.TryGetValue(step.Target.Node, out var peer) || peer.Connection != connection ||
                r.OperationId != step.OperationId || r.StepId != step.StepId ||
                r.Outcome is not ("Succeeded" or "Failed" or "Unknown" or "RolledBack")) throw new HubException("StaleResult");
            CheckPeer(peer);
            var valid = step.Action == "Prepare" ? r.PreparedDigest == step.Digest &&
                r.Observed?.Id == step.ExpectedId && r.Observed?.Generation == step.ExpectedGeneration &&
                r.Observed?.Managed != false && (r.Observed == null || r.Observed.Name == step.Target.Name) &&
                (step.Restore == null || _catalog.CanRestore(step.Target, step.Restore, r.Observed)) :
                step.Action == "Remove" ? r.Observed == null :
                r.Observed is { Managed: true } s && s.Name == step.Target.Name && s.Digest == step.Digest &&
                !string.IsNullOrEmpty(s.Id) && !string.IsNullOrEmpty(s.Generation) &&
                s.Image == _catalog.Resolve(step.Target).Image && s.Running == (step.Target.State == "Running") &&
                (!s.Running || s.Health is null or "healthy") &&
                (step.Action is "Create" or "Replace" ? s.Id != step.ExpectedId : s.Id == step.ExpectedId) &&
                (step.Action != "Restart" || s.Generation != step.ExpectedGeneration) &&
                (step.Action != "Drain" || s.Generation != step.ExpectedGeneration && s.MapShutdown == "Saved");
            var status = r.Outcome == "Succeeded" && !valid ? "Unknown" : r.Outcome;
            if (status == "RolledBack" && (step is not { Action: "Replace", Restore: { } previous } ||
                r.Observed is not { Running: true, Managed: true } restored ||
                string.IsNullOrEmpty(restored.Generation) || restored.Name != previous.Name || restored.Id != step.ExpectedId ||
                restored.Health is not (null or "healthy") || restored.Generation == step.ExpectedGeneration ||
                !_catalog.CanRestore(step.Target, previous, restored))) status = "Unknown";
            var cursor = job.Cursor + (status == "Succeeded" ? 1 : 0);
            if (status == "Succeeded" && cursor < job.Changes.Length) status = "Pending";
            peer.Frame = null;
            Save(job with { Status = status, Cursor = cursor,
                Maintenance = job.OpeningLogin && status == "Succeeded" ? "Off" : job.Maintenance,
                OpeningLogin = job.OpeningLogin && status != "Succeeded", Closing = job.Closing && status != "Succeeded",
                Last = status == "Unknown" ? r with { Outcome = status } : r, Issued = status == "Unknown" ? step : null });
        }
    }

    internal void Acknowledge(Operator actor, Guid operation)
    {
        lock (_gate)
        {
            if (_head is not { Status: "Unknown" or "Issued", Issued: { } step } job ||
                operation != job.OperationId || Now < step.Deadline.AddMinutes(1))
                throw new InvalidDataException("Wait for the in-flight command to expire and inspect the node");
            _revocations?.Refresh();
            Require(step.Target.Node);
            Save(job with { Status = "Abandoned", Issued = null }, actor.Id);
        }
    }
}
