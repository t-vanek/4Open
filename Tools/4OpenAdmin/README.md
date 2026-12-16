# 4OpenAdmin.Client 0.6.3

[Automatic recovery and maintenance](docs/REMOTE-CONTROL.md) are optional per instance. Upgrade the database with `--init-db`. Set `EnableAutomation` alongside `EnableControl`, grant `agents.automation` and `services.start`, then enable recovery on each chosen service. Manual Stop cancels recovery. A Map waits for its own World.

[Remote control through 4OpenAgent](docs/REMOTE-CONTROL.md) adds reviewed Start, Stop and Restart actions for existing Docker containers. Upgrade the host, run `--init-db` and enable control separately for the instance, agent and operator role. The API, desktop and console use the same service plans and per-instance history.

The desktop keeps one navigation history per signed-in instance. A service has the same path from a channel, a process or an alert. Use Alt+Up for the parent and Alt+Left to return to the previous selection.

Open the [instance overview or infrastructure view](docs/DOMAINS.md) in Avalonia or run `overview` and `infrastructure` in the V2 console. The corresponding client methods are `IInstanceReader.GetInstanceOverviewAsync()` and `IInfrastructureReader.GetInfrastructureAsync()`.

Read the current instance using `IInstanceReader.GetInstanceAsync()` or the V2 console command `instance`. See [infrastructure metrics and upgrade notes](docs/INFRASTRUCTURE.md).

[Local setup and tests](docs/README.md) · [Architecture](docs/ARCHITECTURE.md) · [Decisions](docs/DECISIONS.md) · [Roadmap](docs/ROADMAP.md) (Czech)

Avalonia 0.6.3 discovers a trusted 4OpenOrchestrator 0.6.3 instance on startup and after logout.
Use [the deployment guide](DISCOVERY.md) to install a profile for LAN or VPN use.
Without an installed profile the only default is https://localhost:7443/.
The operator signs in directly in Avalonia, including MFA, without a browser or local listener.
With [instance selection](docs/INSTANCES.md) enabled, choose **Instance** above the username.
The [server overview](docs/HERNI-SERVER.md) displays World activity, channel occupancy, map assignments and service health.
Each window has one session. The same operator can open another window for a different agent.
The console shares the limit of one session per operator and instance. The original configuration
still allows one session per account. Instance sessions show the registered service inventory. Each registered service has independent process and CT status. On-demand journalled checks are available for Patch.
`IAgentDiagnostics.GetAgentDiagnosticsAsync` returns the optional `Instance` on the diagnostics page. Each visible service has a stable ID, kind, group, local server number, display name and optional World ID. `MonitoringSupported` indicates a capability. Use the actual observation to determine process health. Start it with `dotnet run --project src/4OpenAdmin.Avalonia -c Release`.
The desktop requires a graphical environment. Headless rendering tests run in 4OpenAdmin.Avalonia.Tests.
The embedded Assets/4Open.png is the original .github/assets/4Open-README.png from this repository.
The source archive includes it so the desktop can build independently of the website and GitHub assets.
See the [4Open visual style guide](src/4OpenAdmin.Avalonia/STYLE.md) for shared resources and module illustrations.

The v2 console supports `items GROUP ID [NAME]`, `announce GROUP|all TEXT`, `send PREVIEW_GUID`
and `game-operation GUID`. Only confirmation can send a message. Keep the operation ID if the
connection is interrupted. Sent means that the transport write completed. The game has no receipt
for player display. The client never resends a message after a lost response. See the host README
for game group restrictions, permissions and the required database upgrade.

## Remote service monitoring

When upgrading a deployment with agents from 0.4.2, back up the control database and run the new host with `--init-db` before restarting it. See the [agent guide](../../Servers/4OpenAgent/README.md) for certificate rotation and recovery testing.

[4OpenAgent](../../Servers/4OpenAgent/README.md) monitors Login, Patch, TLog, World and each Map in the selected instance. The Instance page also shows Map registration and player counts from fresh World reports. The service view separates the node report from the direct CT response. Search for the configured node name to see its current status. Remote actions are disabled by default. The local Compose profile remains unchanged.

Open **Nástroje → Dohled agenta** from the overview or the remote Patch details to inspect the last report, journal health and the last 20 checks. Use **Najít podle ID** to look up an older check. **Ověřit Patch** requests a single observation and records the result. It cannot change the remote process.

For library clients, check `IAgentDiagnostics.SupportsAgentDiagnostics` after opening the session. Call `GetAgentDiagnosticsAsync` with a fresh request ID and an optional operation ID. To request a check, pass a fresh request ID, a unique operation ID, the returned node ID and binding revision to `RequestAgentProbeAsync`. Keep the operation ID to recover the outcome after a lost reply. The server requires `services.read`, group 0 and `agents.read` for both calls, plus `agents.probe` to queue a check.

## Service dependencies and charts

The Dependencies tab shows individual Map registrations reported by an updated TWorld.Server. Each entry includes an instance number, a count of main characters and the time Orchestrator received the report. An older World or Orchestrator still provides aggregate counts. No Map server update is required.

The local admin profile includes Login, Patch and TLog in group 0. Run the setup script with -Admin again before rebuilding the Compose profile. The V2 console command "global" prints host metadata and group 0 telemetry. Stop and restart still require review and confirmation.

With `services.read`, the desktop opens the [operations console](docs/DOMAINS.md). Select a service in **Ovládací panel** to filter the output. Choose **Spravovat** to review and confirm a command directly from the console. Follow the live output, open **Průběh** for individual steps or use **Detail služby** to inspect dependencies. The console is the root of the navigation tree. Click the instance name in the top bar to open its overview. F12, Alt+Home and the logo return to the console. The read-only display keeps the last 1,500 events in session memory.

Use desktop and 4OpenOrchestrator 0.6.3 with 4OpenAgent 0.6.1. Stop the host, back up the control database and run `dotnet FourOpen.Orchestrator.Host.dll --init-db` to add `AgentVerifications`. The console command `progress GUID` reads the saved verification for a single command. `ServiceReadinessEvaluator.Evaluate` separates the command receipt from the operational checks. Open **Spravovat** on any service tab to preview a command, review its impact and confirm it. See [the operator guide](docs/REMOTE-CONTROL.md).

Both components check the impact of a stop or restart. A transition from zero players to a positive count or loss of a known count requires a new preview. The server checks every target again before dispatch. Ordinary changes in a positive count update the display without invalidating the plan. Drain the queue, stop the old host and back up the control database. On a new installation or upgrade from 0.5.0 run `--init-db` before startup to install the permanent registry. The 0.5.1 schema is unchanged.

The accepted report includes `Plan.PlannedSteps` and each reported effect carries the corresponding `StepId`. Older reports may lack these fields. A lost response must be reconciled by operation ID. A conflicting request returns `Busy` while the operation runs or `ReviewRequired` after an uncertain result. Follow the [host recovery procedure](../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) before allowing automatic restarts.

The four counters filter the whole environment. Outages can also require action, so the counts overlap.
A stale snapshot hides live counts and disables management actions. The priority banner remains visible across
searches and filters. Affected rows show the problem and the detail recommends a next step.
The **Historie** tab keeps the last 30 observed changes per service in memory during the session.
It resets on logout or a new server epoch. Use **Moje zásahy** for the operator’s recorded actions.
Confirmed actions stay on the services page. Open the operation from the result banner to review individual steps.
Only unread exceptional results from the operator’s own submissions or restored journal appear here.
Live service issues remain visible independently of read status.

Open **Služby → Topologie** to follow dependencies on the left and inspect affected services on the right.
Selecting a node opens its detail. The service sidebar switches targets without changing the table filters.
Unverified Map registration by itself does not indicate an outage.
See the [host configuration](../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md) for rule types and examples.
The report is advisory only. Existing AutoStart, restart settings and confirmed actions operate independently.
The same SignalR session carries optional policy telemetry. Preview.8 still supports the monitoring view.

The **Výkon** tab shows 5, 15 or 60 minutes of users, sessions and latency.
Each service retains up to 720 samples in memory, at most one every five seconds.
Missing data and replaced connections break the line. Logout and a new server epoch clear the history.
Platform measurements require fresh local host telemetry.

## Desktop notifications

The bell collects monitoring incidents and exceptional outcomes of the signed-in operator’s commands.
Opening the panel leaves unread counts unchanged. Opening a detail or marking all as read clears
the corresponding badges. The first live snapshot seeds existing problems as read. Each subsequent
outage stays open until two distinct healthy replies from the same service connection arrive.
Delayed or offline monitoring produces one shared incident and suspends service evaluation.

The panel retains active incidents and the latest 100 closed entries in memory until logout.
Brief changes between snapshots and events while the application is closed can be missed.
Operation history, the pending operation journal and audit remain separate. No extra connection,
server upgrade or database migration is required for the bell.

## 4OpenOrchestrator · API v2

The new `AdminSessionV2` connects to [FourOpen.Orchestrator.Host](../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md)
over HTTPS and WebSockets. Start the console with
`dotnet run --project src/4OpenAdmin.Console -c Release -- --server https://localhost:7443`.
The standalone console also accepts `--discover` and `--discover --profile NAME`.
The console and the following API example use the system browser. The desktop uses
`ControlServerResolver.DiscoverAsync` followed by `NativeLogin.SignInInteractiveAsync`.

```csharp
var server = new Uri("https://localhost:7443");
await using var session = await AdminSessionV2.SignInAsync(server, ct);
var health = await session.ProbeAsync(ct);
var setting = session.State.AutoStart;
```

`SignInAsync` manages in-memory refresh tokens and renews the WebSocket session.
The lower level `ConnectAsync` accepts a caller-managed token provider. Select
`messagePack: false` for JSON when using that overload. The default is MessagePack.
The console command `audit` reads recent audit records with the `audit.read` permission.

For service monitoring, read one immutable frame from `IDesktopAdminSession.ReadMonitoring()`.
Evaluate each row with `ServiceHealthEvaluator.Evaluate(frame, service)` and check `frame.Source`
before interpreting any measurement as current. A non-live frame is historical. The desktop
blocks actions while the monitoring stream is catching up. Existing `LiveSnapshot`, `WatchAsync`,
`Events` and `Diagnostics` remain available for other consumers.

A single session checks the server clock with Probe. If telemetry or the server monitor cycle
stalls for five seconds, the client requests a shared refresh. The service timeout is strictly
over 60 seconds from the last reply or initial connection. The server epoch, login generation
and individual service link generation are independent. Refreshing an old sample cannot
make it recent. With preview.5 the desktop marks unverifiable replies and processes explicitly.

The Services view offers group, type and status filters, search by service, ID, machine and
localized state, and a virtualized list. Select a row to inspect the last known measurements.
Click a column header to cycle through ascending, descending and default group/ID order.
Ascending reply age shows the newest replies first. Monitoring puts disconnected services
and timeouts first. Missing measurements sort last in both directions. Use the grouping
selector to split results by group (default), operational state, type, host or response status. The selected
order applies within each section. Clearing filters preserves sorting and grouping.

A dash indicates missing or stale data. The full services view offers environment-wide AutoStart for supported local processes.
The management panel shows commands supported by the selected service and the operator’s permissions. Review the
impact, including other managed services in the same group when stopping a World process.

### Service history and audit in preview.8

Upgrade the control database with `--init-db` before starting the new host. The game database is unchanged.
Both readers use the existing personal session and can read while monitoring is delayed.
Capabilities describe the host. The host checks permissions separately for every request.

- `IServiceHistory.ListMyServiceActionsAsync` requires `SupportsServiceHistory` and `operations.read.own`. Use `history [SERVICE_ID]` in the console. Omit the ID for one row per operation. A service ID includes membership in a World stop plan. ID 0 selects global AutoStart.
- `IAuditReader.SearchAuditAsync` requires `SupportsAuditSearch` and `audit.read`. Use `audit-search [OPERATOR_GUID [OPERATION_GUID]]`. An operation ID requires its operator ID. `Handled` describes the call. Check the receipt for the outcome of the change.
- Both console commands show the latest 24 hours. Use `more` immediately after either command to read the next page. Use `report GUID` for the confirmed plan and its steps or `operation GUID` for a legacy receipt. The original `audit` command still works.
- On preview.7, Avalonia retains lookup by ID and a limited audit view of the last 100 events. Service history and audit search are advertised independently.

```csharp
IServiceHistory history = session;
var until = DateTimeOffset.UtcNow;
var query = new ServiceHistoryQuery(Guid.NewGuid(), until.AddDays(-1), until, ServiceId: serviceId);
var page = await history.ListMyServiceActionsAsync(query, ct);
if (page.Continuation != null)
    page = await history.ListMyServiceActionsAsync(query with
        { RequestId = Guid.NewGuid(), Continuation = page.Continuation }, ct);
```

Keep the original UTC interval (inclusive start, exclusive end, at most 31 days), filters and page size
(1–100, default 50) when paging. A cursor expires after 15 minutes or on host restart.
Refresh from the first page after changing filters or receiving `InvalidCursor`.

### Service management since preview.7

Drain the old queue, stop the host, back up the control database and run the new host with
`--init-db` before restarting it. See [the upgrade instructions](../../Servers/4OpenOrchestrator/FourOpen.Orchestrator.Host/README.md).
The upgraded console and desktop require `SupportsServicePlans` for service writes. Earlier
hosts remain usable for monitoring. Older V2 writes to the new host receive `PreviewRequired`.

In the V2 console, `start ID`, `stop ID`, `reconnect ID`, `restart-policy ID on|off` and
`autostart on|off` only preview a change. Check the target IDs, side effects and expiry.
Use `confirm PLAN_GUID` in the same session, then `operation GUID` and `report GUID` with
the printed operation ID. A lost reply calls for a lookup with this ID. Never retry by
creating another ID. The desktop stores pending IDs in the user's local application data,
scoped by trusted endpoint and operator ID.

```csharp
IServiceManagement management = session;
var plan = await management.PreviewServiceActionAsync(new(Guid.NewGuid(), serviceId, "Stop"), ct);
// Display the complete plan and obtain explicit confirmation before continuing.
if (await ConfirmWithOperator(plan, ct))
{
    var id = Guid.NewGuid();
    await RememberOperationId(id, ct);
    var result = await management.ExecuteServiceActionAsync(new(Guid.NewGuid(), id, plan.PlanId), ct);
    // Accepted is pending. Read GetServiceActionReportAsync until the receipt is final.
}
```

`Partial` can indicate a successful stop with a failed restart policy write. Repair the
affected policy separately. A process launch or link close alone cannot prove readiness.
Wait for a new link generation and a fresh sample. An `Unknown` outcome remains uncertain.
Do not log tokens or resume proofs. No connection falls back from v2 to TCP.

## Legacy TCP client (0.1.5 API)


A .NET 10 client library and diagnostic console for the manager endpoint of
4OpenOrchestrator. This release covers login, topology, service status, live
samples, preversion metadata queries and the global auto-start setting.
The client runs without a GUI or a direct database connection.

## Run

From `Tools/4OpenAdmin`, with the .NET 10 SDK installed:

```sh
dotnet build 4OpenAdmin.slnx -c Release
dotnet test 4OpenAdmin.slnx -c Release --no-build
dotnet run --project src/4OpenAdmin.Console -c Release -- --user NAME
```

For the portable console archive, install the .NET 10 runtime and use
`dotnet 4OpenAdmin.Console.dll --user NAME` in the extracted directory.

Control uses **plaintext TCP**. Use localhost or a secure private tunnel.
The default endpoint is 127.0.0.1:3615. Set `--host HOST --port PORT` to change it.
Use a Control operator account (TOPLogin). Enter the password at the hidden
prompt. The console never takes passwords as arguments. For redirected input
use `--stdin` and supply the password as the first line through a trusted pipe,
then one command per line. Protect the input source from logs and shell history.

Use your own operator account. Monitoring, reads and writes share one
operator login and TCP connection. Each person needs a separate account
with the appropriate server role. The old `--operator` flag is accepted
for existing scripts. No password is saved for reconnection.

| Command | Behavior |
|---|---|
| services | Show cached status, users, active users, ping and sample time |
| machines | Show CPU, memory and network measurements when provided |
| groups | List group IDs and names |
| autostart on / autostart off | Change global service auto-start (All, Control, User or Service) |
| refresh | Request the service list again and display it |
| preversions | List preversion files with an All or Control operator login |
| monitor | Follow service snapshots, press Enter to return |
| events | Follow individual decoded updates, press Enter to return |
| diagnostics | Show the session ID, frame counts, requests, last latency, events and log health |
| disconnect | End this session and exit |

Ctrl+C exits. A missing measurement is shown as `no sample`. The current
Control sends platform samples only to roles 1–4. A sample timestamp indicates
receipt by this client, not the age of the server's own observation.

## Use the library

Reference `src/4OpenAdmin.Client/4OpenAdmin.Client.csproj`. Its only project
dependency is the existing FourOpen.Orchestrator.Protocol. The integration tests also build
FourOpen.Orchestrator.Core and FourOpen.Orchestrator.Data. Do not copy production configurations into tests.

```csharp
using FourOpen.Admin.Client;

static async Task WatchAsync(string user, ReadOnlyMemory<char> password, CancellationToken ct)
{
    var client = new AdminClient(TimeSpan.FromSeconds(15));
    await using var session = await client.ConnectAsync(
        new ControlEndpoint("127.0.0.1"), user, password, ct);
    await foreach (var state in session.WatchAsync(ct))
        Console.WriteLine($"Revision {state.Revision}: {state.Services.Count} services");
    Console.WriteLine(await session.Completion);
}
```

- Connect returns only after login, groups, machines, service types, auto-start
  and a service list. Empty lists are valid. Missing measurements are absent
  from the sample dictionaries. Credentials must fit Control's 50-character
  fields and Latin-1 encoding. The caller owns the password memory.
- Each session has a single reader. Immutable snapshots are keyed by service ID.
  Each subscriber gets the current snapshot and then the latest changes.
  Intermediate snapshots may be skipped. Use a separate audit log when every transition matters.
- Concurrent `RefreshServicesAsync` callers share one outstanding request.
  Cancelling one caller leaves the others running. A response timeout ends
  the session because Control has no request correlation IDs. The default
  15-second deadline applies to initialization and each dispatched request.
  Monitoring samples alone do not prove the server can process a request.
- `Completion` gives the terminal reason. After disconnection `Current` is
  historical and `LiveSnapshot` returns null. Dispose the old session and
  explicitly connect again with fresh credentials.
- The protocol accepts 16–65,534 bytes per frame including the header.
  The client validates field boundaries, timestamps, role and login shape.
  It ignores broadcasts outside the monitoring API.

## One operator session in 0.1.5

The client sends only `CT_OPLOGIN_REQ`. Replace calls using the retired
`LoginMode.ReadOnly` with `ConnectAsync(endpoint, user, password, ct)` after
checking that operator access is intended. Explicit `LoginMode.Operator`
still works. A legacy numeric mode of zero fails before a connection opens.
Neither Control's login policy nor its user database has changed.

Control closes both connections on a duplicate operator login. The built-in
TCP client rejects a second simultaneous login for the same host, port and
user in this process, including during initialization. Comparisons ignore
case. Custom transport factories have a separate guard per client. Host
aliases, other processes and other computers are outside this guard. Never
share credentials. A lost session requires an explicit new connection, with
fresh topology, roles and subscriptions. No commands are replayed.

### Detecting an unresponsive connection

The console checks idle connections every 30 seconds. Set `--probe-seconds N`
to change this or use zero to disable probes. In the library, opt in with
`new AdminClient { ProbeInterval = TimeSpan.FromSeconds(30) }`. Use null
to disable them. Probes reuse the same dispatcher, role, service-status
query and timeout as a manual refresh. They do not open a second socket.
Pending work already has a deadline, so probes skip a busy queue. Incoming
broadcasts cannot satisfy a probe. An unanswered probe ends the session
with `SessionEnd.Timeout`. A permission denial disables further probes
without disconnecting. Inspect `ProbesStarted`, `LastProbeSuccess` and
`ProbeDisabledBy` in session diagnostics.

### Writing the global auto-start setting

```csharp
var result = await session.Requests.SendAsync(new SetAutoStartRequest(enabled), ct);
if (result.Outcome == WriteOutcome.Unknown)
    Console.Error.WriteLine("Verify auto-start before issuing another command.");
```

This changes Control's global auto-start flag. It does not start or stop
individual services. Control broadcasts the flag to all managers without
a command ID. The dispatcher sends a status query immediately after the
write on the same ordered connection. It consumes that reply before
releasing the queue, so broadcasts and denials still reach the right
consumers. The status reply itself contains no auto-start flag.

- `Observed` means the latest flag broadcast during this operation matched
  the requested value when the status reply arrived. Another operator
  could have made the change. This gives no guarantee of persistence.
- `Unknown` covers missing or conflicting broadcasts and a lost connection
  or timeout after dispatch. The client records a failed request and emits
  `WriteUnconfirmed`. Verify the setting before trying again. An explicit
  denial raises `UnauthorizedAccessException`. In scripted console mode,
  an unknown or denied write exits with code 1.
- Each write has its own queue slot. Cancellation can withdraw it while
  queued. After dispatch, the caller waits for the outcome or the existing
  request deadline. Reads cannot share a reply across a write. The ordinary
  service refresh and event stream continue to update the same session.

## Diagnostics and logging in 0.1.4

Use `diagnostics` at any time during a session. Logging is off by default.
Add `--log-level debug`, `info`, `warning` or `error` to select the minimum level.
For example, run `dotnet 4OpenAdmin.Console.dll --user NAME --log-level debug`,
then enter `refresh`, `diagnostics` and `disconnect`. The console writes one
JSON object per log entry to stderr alongside human-readable notices. Filter
lines starting with `{` to collect JSON. Command results remain on stdout
and may contain server data such as machine names or file paths.

The library does not require a logging package. Supply an asynchronous sink
to forward entries to your application's logging infrastructure.

```csharp
await using var log = new AdminLog(entry =>
{
    Console.Error.WriteLine($"{entry.Timestamp:O} {entry.SessionId} {entry.Level} " +
        $"{entry.Event} {entry.RequestId} {entry.Query} {entry.Duration} {entry.Error}");
    return ValueTask.CompletedTask;
}, AdminLogLevel.Debug, capacity: 256);

var client = new AdminClient { Log = log };
await using var session = await client.ConnectAsync(
    new ControlEndpoint("127.0.0.1"), user, password, ct);
await session.RefreshServicesAsync(ct);
SessionDiagnostics stats = session.Diagnostics;
Console.WriteLine($"Requests completed successfully: {stats.Requests.Succeeded}");
```

- A connection attempt gets a unique session ID before login. Local request
  IDs correlate dispatcher entries within that session. Neither ID is sent
  to Control. Time stamps use UTC and durations use a monotonic clock.
- Entries carry only typed metadata. They omit credentials, host, packet
  contents, arbitrary type names, request values, exception text and stack
  traces. Custom queries are reported as `Extension`. Raw exceptions and
  application data must be handled separately and can contain sensitive text.
- Share a log across clients if needed. One worker delivers entries in queue
  order. A full queue or closed log discards new entries and increments
  `DroppedCount`. A throwing sink increments `WriteFailures` and later entries
  still run. These counters belong to the log. This is a best-effort diagnostic
  stream. Dispose subscriptions and sessions first, then await log disposal
  to drain the queue. A sink must eventually return. A sink closing its own
  log skips the wait for its own worker.
- `session.Diagnostics` is available even with logging off and after shutdown.
  Frame counts include login and initial topology, count complete frames
  before decoding and include only successful writes. Request counts start
  after initialization. `Accepted` counts distinct queued requests, `Shared`
  counts extra waiters and `Rejected` counts validation failures and a full
  queue. Pending requests include the active one. Each accepted request ends as
  succeeded, failed or cancelled. Cancellation counts only queries abandoned
  before dispatch. `LastDuration` measures dispatch to reply or failure,
  excluding time in the queue.
- Events count publications, even with no subscribers. Drops count individual
  deliveries lost to full subscription queues. Handler failures count faulty
  subscriptions. Background callbacks may finish after session shutdown.
- The original exception types and `Completion` remain available. Use
  `AdminErrors.Classify(exception)` for a typed code and `AdminErrors.Describe(code)`
  for safe display text. A rejected login differs from a remote close.
  A denied request or failed callback leaves the session usable. For a
  terminal fault inspect `EndReason` and `TerminalError`. Normal disposal
  leaves `TerminalError` null. There is no automatic retry.

## Event subscriptions in 0.1.3

Use `session.Current` for current state, `WatchAsync` for an initial snapshot
followed by the latest available revisions, or `session.Events` for individual
notifications after subscription. The event stream is local to one session.
It does not replay login or initial topology packets.

```csharp
await using var subscription = session.Events.Subscribe<ServiceStatusChanged>(
    (change, ct) =>
    {
        Console.WriteLine($"{change.ServiceId.Value}: {change.Previous} -> {change.Current}");
        return ValueTask.CompletedTask;
    }, capacity: 32);

await subscription.Completion.WaitAsync(cancellationToken);
if (subscription.Error is not null) Console.Error.WriteLine(AdminErrors.Describe(AdminErrorCode.Handler));
Console.WriteLine($"Dropped: {subscription.DroppedCount}");
```

A class implementing `IEventHandler<T>` can be passed directly to `Subscribe`.
The handler receives a cancellation token and can await another session query.
UI code must marshal changes to its own UI thread.

| Subscription type | Notifications |
|---|---|
| IAdminEvent | All notifications, including registered extensions |
| SnapshotChanged | Every new snapshot including service refresh, topology and all four subtypes below |
| ServiceStatusChanged | A service ID, previous state and reported state |
| AutoStartChanged | Reported auto-start flag |
| ServiceSampleReceived | A service ID and live sample |
| MachineSampleReceived | A machine ID and platform sample |

Every snapshot event includes the immutable snapshot for its revision.
`Current` can already be newer when a subscriber runs. Query replies and
denials are routed to the dispatcher. A service-list reply also publishes a
separate snapshot notification. Preversion replies do not alter the snapshot.

Each subscription has one ordered worker and a private bounded channel. The
default capacity is 64 waiting notifications. On overflow the oldest waiting
notification is dropped and that subscription's `DroppedCount` increases.
A failing callback stops its own subscription. Await `Completion` and inspect
`Error` to detect the failure. No callback runs on the packet reader.

Disposing a subscription or ending a session requests cancellation and
discards queued work. Session shutdown does not wait for third-party callbacks.
Use `await subscription.DisposeAsync()` to wait for an in-progress callback
to return. Self-unsubscription skips that wait to avoid a deadlock.
Handlers should observe the supplied token.

## Modular Control handlers

The default `ControlProtocol` registers service, topology, sample and preversion
handlers for each connection. To add trusted extensions, pass a configuration
callback to the protocol factory.

```csharp
var client = new AdminClient(
    endpoint => new TcpTransport(endpoint),
    () => new ControlProtocol(handlers =>
    {
        handlers.RegisterQuery(new MyQueryHandler());
        handlers.RegisterEvent(myEventId, DecodeMyEvent);
    }));
```

The example assumes your own message IDs and implementations. A complete
in-memory example is in [HandlerTests](tests/4OpenAdmin.Client.Tests/HandlerTests.cs).
Use only operations supported by the target server.

- Implement `IRequestHandler<TRequest,TResponse>` for an idempotent query
  with its own request and reply IDs, required role, encoder and decoder.
  The registry enforces the declared minimum role before sending.
  Control checks permissions independently.
- Event decoders accept a payload and return an `IAdminEvent` or null.
  Both kinds of decoder operate on the body without the 16-byte header.
  Validate all fields, reject malformed data with `InvalidDataException`
  and avoid blocking. Decoders run on the receiver. Application logic
  belongs in event subscribers.
- Registration closes at the end of the configuration callback. Duplicate
  message IDs and query types are rejected. Unknown IDs are ignored.
  Existing login, request dispatcher and custom protocol APIs remain available.

## Typed requests

An open session owns an `IRequestDispatcher` at `session.Requests`. Call
`SendAsync` with an `IRequest<TResponse>` to infer the reply type from the
query. Login and initial topology loading are part of `ConnectAsync`.

```csharp
ServiceListResponse status = await session.Requests.SendAsync(new GetServicesRequest(), ct);
Console.WriteLine(status.Snapshot.Services.Count);

if (session.Info.Role is AdminRole.All or AdminRole.Control)
{
    PreVersionListResponse versions = await session.Requests.SendAsync(new GetPreVersionsRequest(), ct);
    foreach (var file in versions.Files)
        Console.WriteLine($"{file.BetaVersion} {file.Name} {file.Size}");
}
```

| Request | Control request and response | Access |
|---|---|---|
| SetAutoStartRequest | CT_SERVICEAUTOSTART_REQ, broadcast and status refresh | Operator role All, Control, User or Service |
| GetServicesRequest | CT_SERVICESTAT_REQ / ACK | Any authenticated session |
| GetPreVersionsRequest | CT_PREVERSIONTABLE_REQ / ACK | Operator role All or Control |

The Control server returns an empty preversion table when its database is
unavailable or the query fails. An empty list alone cannot confirm whether
a database contains any files. No files are transferred by this query.

### Ordering, cancellation and errors

- Each dispatcher has one active request and a FIFO queue. Control sends
  no request ID and its permission denial has no request type. The next
  distinct request waits for the current response. The limit is 64 distinct
  outstanding requests per session including the active one.
- Equal query records on the same side of a write share a response, including calls through
  `RefreshServicesAsync`. Only the active query's declared reply type can
  satisfy it. Live updates still reach `WatchAsync` and do not consume replies.
- The timeout starts at dispatch. Pass a cancellation token to bound your
  own wait including time in the queue. When the last waiter cancels before
  dispatch, the query is removed. After dispatch, the client consumes the
  reply even when all callers have cancelled.
- Invalid permissions fail locally with `UnauthorizedAccessException`.
  Control checks permissions independently. A server denial fails only the
  active query and its waiters. Unsupported queries fail with
  `NotSupportedException`. A full queue rejects a new distinct query with
  `InvalidOperationException`. Argument and admission errors can be synchronous.
- On a timeout, invalid packet, disconnect or disposal the queue closes.
  Unsent requests fail. A dispatched write may have an unknown outcome.
  Reconnect explicitly. No queued request is replayed on another session.

### Adding a query to an adapter

Define an immutable request record and a distinct reply implementing
`IAdminMessage`. Implement `IAdminProtocol.ValidateRequest` to admit only
supported, idempotent queries for that session. Implement `EncodeRequest`
and `DecodeMessage` in the adapter. Keep request validation synchronous and
free of side effects. Map unrelated monitoring updates to `SnapshotChanged`.
Adapters from 0.1.1 inherit a bridge for service queries. The dispatcher
does not send arbitrary packets or infer authorization from a response type.
See [AdapterTests](tests/4OpenAdmin.Client.Tests/AdapterTests.cs) for a
parameterized custom protocol example.

## Transport and protocol adapters

The original `new AdminClient()` and `new AdminClient(timeout)` entry points
still select TCP and Control. The equivalent explicit configuration is

```csharp
var client = new AdminClient(
    endpoint => new TcpTransport(endpoint),
    () => new ControlProtocol(),
    timeout: TimeSpan.FromSeconds(15));
```

Each factory must return a fresh instance per connection. Multiple sessions
may use the same client. The client owns the transport during initialization.
Once connected, the session owns it until shutdown. Always await disposal.
The protocol keeps frame and topology state for one connection.

- `ITransport` carries ordered bytes. One read and one write may overlap.
  Successful sends consume the supplied memory before returning. Reads may
  be short. Zero from a nonempty read indicates EOF. Cancellation must
  interrupt pending I/O so that shutdown can drain both directions.
  Transports are single-use. Disconnect closes the endpoint permanently.
- `InMemoryTransport.CreatePair()` returns two independent endpoints of a
  duplex stream. Pass one to a single connection through the transport
  factory and connect the other endpoint in the test. Each direction has
  a bounded queue of 8 KiB chunks. Capacity defaults to 16. The stream
  copies bytes and preserves unread data across short reads.
- `IAdminProtocol` defines login and status encoding, incremental framing,
  login validation and updates. Only the receive loop decodes after login.
  Request encoding can run concurrently. Return a fresh login array since
  the client clears it after sending. Reject invalid frames with
  `InvalidDataException`. Return null until topology is complete or for
  unrelated broadcasts. Set `AdminUpdate.IsServiceList` only for actual
  service-list replies. Other updates must leave pending refreshes untouched.
- `ControlProtocol` uses FourOpen.Orchestrator.Protocol and exposes typed service states
  through `ServiceInfo.Status`. The existing numeric `StatusCode` is retained.
  Changing the transport does not change the Control packet layout. The
  built-in TCP implementation still sends plaintext.

See [AdapterTests](tests/4OpenAdmin.Client.Tests/AdapterTests.cs) for a
socket-free Control handshake and an alternate one-byte protocol.

## Verification

The unit tests cover encoding, framing and the snapshot accumulator. Integration
tests require localhost TCP. They use ephemeral ports, production ControlService
and PacketConnection with test-only external adapters, plus a scripted peer
for cancellation, concurrency and malformed responses. The console test starts
the real executable through dotnet. No live operator credentials or SQL are used.
