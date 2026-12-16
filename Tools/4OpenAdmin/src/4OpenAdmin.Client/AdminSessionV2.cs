using Microsoft.Extensions.DependencyInjection;
using System.Collections.Immutable;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;

namespace FourOpen.Admin.Client;

public sealed class ControlException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public delegate Task<AgentChoice> SelectAgentAsync(IReadOnlyList<AgentChoice> nodes, CancellationToken token);

/// <summary>One authenticated WebSocket. A command is never replayed by the reconnect loop.</summary>
public sealed class AdminSessionV2 : IDesktopAdminSession, IServiceManagement, IServiceHistory, IAuditReader, IConnectionDiagnostics, IOperatorSecurity, IAgentDiagnostics, IRealmReader, IInstanceReader, IInfrastructureReader
{
    private readonly HubConnection _hub;
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource<SessionEnd> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DiagnosticsState _diagnostics = new();
    private readonly SessionEvents _events;
    private readonly CancellationTokenSource _stop = new();
    private OpenedSession? _session;
    private Snapshot? _state;
    private readonly MonitoringCoordinator _monitor = new(TimeProvider.System);
    private Task? _watchdog;
    private Task<ClusterSnapshot>? _refresh;
    private long _resetRevision;
    private bool _gap;

    public MonitoringFrame ReadMonitoring()
    {
        lock (_gate)
        {
            return _monitor.Read(_live && _disposed == 0 && !Completion.IsCompleted);
        }
    }

    private bool _live;
    private int _disposed;
    private Task? _renewal;
    private Task? _connectionLoop;
    private TaskCompletionSource _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _rotate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _rotated;
    private readonly ConnectionHealth _link = new(TimeProvider.System);
    private readonly SemaphoreSlim _retryNow = new(0, 1), _probeNow = new(0, 1), _renewNow = new(0, 1);
    private bool _forced, _subscribed;
    public ConnectionReport ReadConnection() { lock (_gate) return _link.Report(); }
    public void RetryNow() => Signal(LinkEvent.Manual);

    private void NetworkChanged(object? sender, EventArgs args) =>
        Signal(Server.IsLoopback || NetworkInterface.GetIsNetworkAvailable() ? LinkEvent.NetworkChanged : LinkEvent.NetworkDown);

    internal void Signal(LinkEvent reason)
    {
        lock (_gate)
        {
            if (_disposed != 0 || Completion.IsCompleted) return;
            if (reason is LinkEvent.NetworkDown or LinkEvent.NetworkChanged)
                _link.Network(reason == LinkEvent.NetworkChanged);
            else _link.Record(reason);
            if (reason == LinkEvent.NetworkDown) return;
            var signal = _live ? _probeNow : _retryNow;
            if (signal.CurrentCount == 0) signal.Release();
            if (_renewNow.CurrentCount == 0) _renewNow.Release();
        }
    }
    private long _revision, _success, _failed;
    private int _pending;

    public IEventStream Events => _events;
    public Task<SessionEnd> Completion => _closed.Task;
    public ClusterSnapshot? LiveSnapshot { get { lock (_gate) return _live && !_gap ? Current : null; } }
    public ClusterSnapshot Current { get; private set; } = null!;
    public Snapshot State { get { lock (_gate) return _state ?? throw new InvalidOperationException(); } }
    public IReadOnlyList<string> Permissions => _session?.Permissions ?? [];
    public long Generation => _session?.Generation ?? 0;
    public SessionDiagnostics Diagnostics => _diagnostics.Snapshot(new(_success + _failed + _pending,
        0, 0, _success, _failed, 0, _pending, null));

    public static async Task<AdminSessionV2> SignInAsync(Uri server, CancellationToken token = default, SelectAgentAsync? select = null)
    {
        var grant = await BrowserLogin.AuthorizeAsync(server, token);
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
        return await ConnectWithRenewal(server, grant, client, null, token, select);
    }

    internal static async Task<AdminSessionV2> ConnectWithRenewal(Uri server, BrowserLogin.Grant grant,
        HttpClient client, Action<HttpConnectionOptions>? configure, CancellationToken token, SelectAgentAsync? select = null, AgentTarget? initial = null)
    {
        try
        {
            var issued = new IssuedGrant(grant, DateTimeOffset.UtcNow);
            var session = await ConnectAsync(server, () =>
            {
                var latest = Volatile.Read(ref issued);
                if (DateTimeOffset.UtcNow >= latest.Expires) throw new IOException("Waiting for token renewal.");
                return Task.FromResult<string?>(latest.Grant.Access);
            }, configure, token, select: select, initial: initial);
            session._renewal = session.Renew(client, server, () => Volatile.Read(ref issued), value => Volatile.Write(ref issued, value));
            return session;
        }
        catch { client.Dispose(); throw; }
    }

    private sealed record IssuedGrant(BrowserLogin.Grant Grant, DateTimeOffset Issued)
    {
        public DateTimeOffset Expires => Issued + Grant.Lifetime;
        public DateTimeOffset RefreshAt => Issued + Grant.Lifetime * 0.85;
    }

    private async Task Renew(HttpClient client, Uri server, Func<IssuedGrant> current, Action<IssuedGrant> update)
    {
        using (client)
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    lock (_gate) _link.Token(TokenStatus.Valid, current().Expires);
                    while (current().RefreshAt - DateTimeOffset.UtcNow is { Ticks: > 0 } remaining)
                        await _renewNow.WaitAsync(remaining, _stop.Token).ConfigureAwait(false);
                    var started = DateTimeOffset.UtcNow;
                    for (int attempt = 0; ; attempt++)
                    {
                        try
                        {
                            lock (_gate) _link.Token(TokenStatus.Refreshing);
                            var grant = await BrowserLogin.RefreshAsync(client, server, current().Grant, _stop.Token);
                            update(new(grant, DateTimeOffset.UtcNow));
                            lock (_gate)
                            {
                                _link.Record(LinkEvent.Renewed);
                                // An offline handshake may have just rejected the expired access token.
                                if (!_live && _retryNow.CurrentCount == 0) _retryNow.Release();
                            }
                            break;
                        }
                        catch (Exception ex) when (Transient(ex) && !_stop.IsCancellationRequested)
                        {
                            lock (_gate)
                            {
                                _link.Token(TokenStatus.Waiting);
                                _link.Record(LinkEvent.RenewalFailed);
                            }
                            await _renewNow.WaitAsync(ConnectionHealth.Delay(attempt, DateTimeOffset.UtcNow - started), _stop.Token);
                        }
                    }
                    // Token renewal must continue even if the WebSocket is offline for a full token lifetime.
                    _ = RequestRotation();
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch
            {
                lock (_gate) _link.Token(TokenStatus.Rejected);
                End(SessionEnd.TransportError);
                await _hub.StopAsync();
            }
        }
    }

    internal Task CycleConnection(CancellationToken token) => RequestRotation().WaitAsync(token);

    private Task RequestRotation()
    {
        lock (_gate)
        {
            if (_rotated != null) return _rotated.Task;
            if (!_live || _disposed != 0) return Task.CompletedTask;
            _rotated = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _rotate.TrySetResult();
            return _rotated.Task;
        }
    }

    private static bool Transient(Exception error) => error switch
    {
        ControlException e => e.Code is "NotReady" or "DependencyUnavailable" or "Disconnected",
        HttpRequestException e => e.StatusCode is null or System.Net.HttpStatusCode.RequestTimeout
            or System.Net.HttpStatusCode.TooManyRequests or >= System.Net.HttpStatusCode.InternalServerError,
        InvalidDataException => false,
        IOException or System.Net.WebSockets.WebSocketException or TimeoutException or OperationCanceledException => true,
        _ => false
    };

    // One owner for both planned token rotation and unexpected disconnects. Never queue hub commands here.
    private async Task MaintainConnectionAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.WhenAny(_lost.Task, _rotate.Task).WaitAsync(token).ConfigureAwait(false);
                bool planned = _rotate.Task.IsCompleted;
                if (planned && !_lost.Task.IsCompleted)
                {
                    bool forced;
                    lock (_gate) { _live = false; forced = _forced; }
                    if (!forced)
                    {
                        try
                        {
                            while (Volatile.Read(ref _pending) > 0) await Task.Delay(20, token);
                            var id = Guid.NewGuid();
                            await Call<ClosedSession>("SuspendSession", id, new Query(id), token, true);
                        }
                        catch (Exception ex) when (Transient(ex) || _hub.State != HubConnectionState.Connected) { }
                    }
                    await _hub.StopAsync(token);
                }
                // StopAsync can finish before the Closed handler runs. Drain it before replacing the signal.
                await _lost.Task.WaitAsync(token);
                await ReconnectAsync(planned, token);
                if (planned)
                {
                    lock (_gate)
                    {
                        _rotate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        _forced = false;
                        _rotated?.TrySetResult();
                        _rotated = null;
                    }
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            End(error is InvalidDataException ? SessionEnd.ProtocolError : SessionEnd.TransportError);
            await _hub.StopAsync();
        }
    }

    private async Task ReconnectAsync(bool planned, CancellationToken token)
    {
        var since = DateTimeOffset.UtcNow;
        for (int attempt = 0; ; attempt++)
        {
            if (!planned || attempt > 0)
            {
                var delay = ConnectionHealth.Delay(attempt, DateTimeOffset.UtcNow - since);
                lock (_gate) _link.Waiting(delay);
                await _retryNow.WaitAsync(delay, token);
            }
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!planned || attempt > 0) _link.Trying();
            }
            bool started = false;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                await _hub.StartAsync(timeout.Token);
                started = true;
                await Open(token);
                lock (_gate)
                {
                    if (_live)
                    {
                        _retryNow.Wait(0);
                        _link.Opened();
                    }
                }
                return;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                (Transient(ex) || ex is ControlException { Code: "AlreadyLoggedIn" } && DateTimeOffset.UtcNow - since < TimeSpan.FromSeconds(30) ||
                 started && _hub.State != HubConnectionState.Connected && ex is not ControlException))
            {
                lock (_gate) _link.Interrupted(LinkEvent.Interrupted);
                if (!started) continue;
                lock (_gate) _live = false;
                await _hub.StopAsync(token);
                await _lost.Task.WaitAsync(token);
            }
        }
    }

    public static Task<AdminSessionV2> ConnectAsync(Uri server, Func<Task<string?>> accessToken,
        CancellationToken token = default) => ConnectAsync(server, accessToken, null, token);

    public static Task<AdminSessionV2> ConnectAsync(Uri server, Func<Task<string?>> accessToken,
        bool messagePack, CancellationToken token = default) => ConnectAsync(server, accessToken, null, token, messagePack);

    public static Task<AdminSessionV2> ConnectToAgentAsync(Uri server, Func<Task<string?>> accessToken,
        SelectAgentAsync select, CancellationToken token = default) =>
        ConnectAsync(server, accessToken, null, token, select: select);

    internal static async Task<AdminSessionV2> ConnectAsync(Uri server, Func<Task<string?>> accessToken,
        Action<HttpConnectionOptions>? configure, CancellationToken token, bool messagePack = true, SelectAgentAsync? select = null, AgentTarget? initial = null)
    {
        var session = new AdminSessionV2(server, accessToken, configure, messagePack);
        try
        {
            await session._hub.StartAsync(token);
            await session.Open(token, select, initial);
            lock (session._gate) session._link.Opened();
            if (!OperatingSystem.IsBrowser())
            {
                NetworkChange.NetworkAddressChanged += session.NetworkChanged;
                session._subscribed = true;
                NetworkChange.NetworkAvailabilityChanged += session.NetworkChanged;
            }
            session._connectionLoop = session.MaintainConnectionAsync(session._stop.Token);
            session._watchdog = session.MonitorAsync(session._stop.Token);
            return session;
        }
        catch { await session.DisposeAsync(); throw; }
    }

    private AdminSessionV2(Uri server, Func<Task<string?>> accessToken, Action<HttpConnectionOptions>? configure, bool messagePack)
    {
        Server = server;
        _events = new(_diagnostics);
        var builder = new HubConnectionBuilder().WithUrl(BrowserLogin.Endpoint(server, "/admin/v2"), o =>
        {
            o.Transports = HttpTransportType.WebSockets;
            o.SkipNegotiation = true;
            o.AccessTokenProvider = accessToken;
            configure?.Invoke(o);
        });
        if (messagePack) builder.AddMessagePackProtocol();
        _hub = builder.Build();
        _hub.Closed += error =>
        {
            lock (_gate)
            {
                _live = false;
                if (_disposed == 0 && !Completion.IsCompleted && !_rotate.Task.IsCompleted)
                    _link.Interrupted(error switch
                    {
                        TimeoutException => LinkEvent.NoResponse,
                        System.Net.WebSockets.WebSocketException => LinkEvent.SocketClosed,
                        IOException => LinkEvent.TransportFailure,
                        _ => LinkEvent.Interrupted
                    });
                _lost.TrySetResult();
            }
            return Task.CompletedTask;
        };
        _hub.On<AutoStartChange>("AutoStartChanged", e => Change(e.Cursor, s => s with { AutoStart = e.Setting }));
        _hub.On<ServiceChange>("ServiceChanged", e => Change(e.Cursor, s => s with
        {
            Services = s.Services.Any(item => item.Id == e.Service.Id)
                ? s.Services.Select(item => item.Id == e.Service.Id ? e.Service : item).ToArray()
                : [.. s.Services, e.Service]
        }));
        _hub.On<Telemetry>("TelemetryReceived", sample =>
        {
            lock (_gate)
                if (_live && _state is { } state && state.Cursor.ServerEpoch == sample.ServerEpoch &&
                    sample.SampleSequence > state.Latest.SampleSequence)
                    Publish(state with { Latest = sample });
        });
        _hub.On<ResetNotice>("SnapshotRequired", _ => Recover());
        _hub.On<EndNotice>("SessionEnded", _ => End(SessionEnd.RemoteClosed));
    }

    public AgentChoice? SelectedAgent => _session?.SelectedAgent;

    private async Task Open(CancellationToken token, SelectAgentAsync? select = null, AgentTarget? initial = null)
    {
        var target = _session?.SelectedAgent?.Target ?? initial;
        Task<OpenedSession> Handshake(OpenedSession? previous)
        {
            var id = Guid.NewGuid();
            return Call<OpenedSession>("OpenSession", id,
                new OpenSessionRequest(id, 2, previous?.SessionId, previous?.ResumeProof) { Target = target, SupportsAgentControl = true, SupportsAgentAutomation = true }, token, true);
        }
        var previous = _session;
        OpenedSession opened;
        try { opened = await Handshake(previous); }
        catch (ControlException ex) when (ex.Code == "AgentSelectionRequired" && previous == null && target == null)
        {
            var id = Guid.NewGuid();
            var directory = await Call<AgentDirectory>(nameof(IAdminHubV2.ListAgentNodes), id, new Query(id), token, true);
            if (directory.Nodes is not { Length: > 0 and <= 255 } nodes) throw new ControlException("Forbidden");
            var selected = nodes.Length == 1 ? nodes[0] : select == null ? throw new ControlException("AgentSelectionRequired")
                : await select(Array.AsReadOnly(nodes), token);
            if (selected == null || !nodes.Contains(selected)) throw new ControlException("Forbidden");
            target = selected.Target;
            opened = await Handshake(null);
        }
        catch (ControlException ex) when (ex.Code == "SessionExpired" && previous != null && previous.OperatorId != Guid.Empty)
        {
            // Host restart or expired reservation. Only the authenticated operator can open a fresh session.
            opened = await Handshake(null);
        }
        if (target != opened.SelectedAgent?.Target || previous != null && previous.OperatorId != opened.OperatorId)
            throw new ControlException("Forbidden");
        lock (_gate)
        {
            if (Completion.IsCompleted || _disposed != 0 || _lost.Task.IsCompleted) throw new ControlException("Disconnected");
            // Server generations start at one again after expiration. Keep local previews and reads fenced.
            if (previous != null && opened.Generation <= previous.Generation)
                opened = opened with { Generation = previous.Generation + 1 };
            _session = opened;
            _refresh = null;
            _gap = true;
            Publish(opened.InitialState);
            _monitor.Invalidate();
            _live = true;
        }
        await RefreshServicesAsync(token);
    }

    private async Task Change(Cursor cursor, Func<Snapshot, Snapshot> apply)
    {
        lock (_gate)
        {
            if (!_live || _state == null) return;
            if (cursor.ServerEpoch == _state.Cursor.ServerEpoch)
            {
                if (cursor.Sequence <= _state.Cursor.Sequence) return;
                if (cursor.Sequence == _state.Cursor.Sequence + 1)
                {
                    Publish(apply(_state) with { Cursor = cursor });
                    return;
                }
            }
        }
        await Recover();
    }

    private async Task Recover()
    {
        lock (_gate)
        {
            if (!_live || _disposed != 0) return;
            _gap = true;
            _resetRevision++;
            _monitor.Invalidate();
        }
        try { await RefreshServicesAsync(_stop.Token); }
        catch (Exception) when (_stop.IsCancellationRequested || _hub.State != HubConnectionState.Connected) { }
        catch (Exception ex) when (ex is ControlException or IOException or OperationCanceledException or TimeoutException)
        {
            // The watchdog retries transient errors while the view remains stale.
        }
        catch { End(SessionEnd.ProtocolError); await _hub.StopAsync(); }
    }

    private async Task MonitorAsync(CancellationToken token)
    {
        var next = DateTimeOffset.MinValue;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var before = DateTimeOffset.UtcNow;
                bool immediate = await _probeNow.WaitAsync(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                var now = DateTimeOffset.UtcNow;
                if (ConnectionHealth.Woke(before, now))
                {
                    Signal(LinkEvent.Wake);
                    continue;
                }
                if (!immediate && now < next) continue;
                bool refresh;
                OpenedSession? session;
                lock (_gate)
                {
                    if (!_live || _disposed != 0) continue;
                    session = _session;
                    _monitor.Read(true);
                    refresh = _gap || _monitor.NeedsRefresh;
                    if (!immediate && !refresh && !_monitor.NeedsProbe) continue;
                }
                bool responded = false;
                try
                {
                    var sent = TimeProvider.System.GetTimestamp();
                    var id = Guid.NewGuid();
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    var health = await Call<Health>("Probe", id, new Query(id), timeout.Token, true);
                    responded = true;
                    lock (_gate)
                    {
                        if (!_live || session != _session) continue;
                        _link.Responded(TimeProvider.System.GetElapsedTime(sent));
                        if (health.ServerEpoch != _state?.Cursor.ServerEpoch)
                        {
                            _monitor.Invalidate();
                            refresh = true;
                        }
                        else _monitor.Calibrate(health, sent);
                    }
                    if (refresh) await RefreshServicesAsync(token);
                }
                catch (ControlException ex) when (ex.Code == "Forbidden")
                {
                    if (session != _session) continue;
                    End(SessionEnd.RemoteClosed);
                    await _hub.StopAsync();
                    return;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    lock (_gate)
                    {
                        if (session != _session || !_live) continue;
                        _monitor.Invalidate();
                        // Slow monitoring alone must never tear down a responsive control connection.
                        if (!responded && ex is not ControlException && _link.Missed())
                        {
                            _link.Interrupted(LinkEvent.NoResponse);
                            _forced = true;
                            _ = RequestRotation();
                        }
                    }
                    refresh = true;
                }
                next = refresh ? DateTimeOffset.UtcNow.AddSeconds(3) : DateTimeOffset.MinValue;
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
    }

    private void Publish(Snapshot state)
    {
        var previous = _state;
        _monitor.Publish(state, Generation);
        _state = state;
        Current = new(++_revision, DateTimeOffset.UtcNow, state.AutoStart.Enabled,
            state.Groups.ToImmutableDictionary(g => g.Id, g => g.Name),
            state.Machines.ToImmutableDictionary(m => m.Id, m => m.Name),
            state.ServiceTypes.ToImmutableDictionary(t => t.Id, t => t.Name),
            state.Services.ToImmutableDictionary(s => new ServiceId(s.Id), s =>
                new ServiceInfo(new(s.Id), s.GroupId, s.TypeId, s.InstanceId, s.MachineId, s.Name, s.StatusCode)),
            state.Latest.Services.ToImmutableDictionary(s => new ServiceId(s.ServiceId), s =>
                new ServiceSample(s.Sessions, s.Users, s.ActiveUsers, s.PeakUsers, s.PeakAt, s.PingMs,
                    s.StopCount, s.LastStopAt, s.ReceivedAt)),
            state.Latest.Machines.ToImmutableDictionary(m => m.MachineId, m =>
                new MachineSample(m.Cpu, m.Memory, m.Network, m.ReceivedAt)));
        _events.Publish(previous != null && previous.AutoStart != state.AutoStart
            ? new AutoStartChanged(Current, state.AutoStart.Enabled) : new SnapshotChanged(Current));
    }

    private async Task<T> Call<T>(string method, Guid id, object argument, CancellationToken token, bool allowStale = false)
        where T : class
    {
        if (!allowStale && LiveSnapshot == null) throw new ControlException("Disconnected");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        Interlocked.Increment(ref _pending);
        Interlocked.Increment(ref _diagnostics.FramesSent);
        try
        {
            var reply = await _hub.InvokeAsync<Reply<T>>(method, argument, timeout.Token);
            Interlocked.Increment(ref _diagnostics.FramesReceived);
            if (reply.RequestId != id || (reply.Error == null) == (reply.Result == null)) throw new InvalidDataException();
            if (reply.Error != null) throw new ControlException(reply.Error.Code);
            Interlocked.Increment(ref _success);
            return reply.Result!;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested && !token.IsCancellationRequested)
        {
            Interlocked.Increment(ref _failed);
            throw new ControlException("Disconnected");
        }
        catch { Interlocked.Increment(ref _failed); throw; }
        finally { Interlocked.Decrement(ref _pending); }
    }

    public Task<ClusterSnapshot> RefreshServicesAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_live || _session == null || _disposed != 0) throw new ControlException("Disconnected");
            // Caller cancellation must not cancel another reader's recovery.
            if (_refresh == null || _refresh.IsCompleted)
                _refresh = RefreshCore(_session);
            return _refresh.WaitAsync(token);
        }
    }

    private async Task<ClusterSnapshot> RefreshCore(OpenedSession session)
    {
        await Task.Yield();
        while (true)
        {
            long revision;
            lock (_gate) revision = _resetRevision;
            var id = Guid.NewGuid();
            var snapshot = await Call<Snapshot>("GetSnapshot", id, new Query(id), _stop.Token, true);
            lock (_gate)
            {
                if (!_live || _session != session || _disposed != 0 || _hub.State != HubConnectionState.Connected)
                    throw new ControlException("Disconnected");
                Publish(MonitoringCoordinator.Merge(_state!, snapshot));
                if (revision != _resetRevision) continue;
                _gap = false;
                _monitor.Synchronized();
                return Current;
            }
        }
    }

    public Task<ItemSearchResult> FindItemsAsync(FindItemsQuery request, CancellationToken token = default) =>
        Call<ItemSearchResult>("FindItems", request.RequestId, request, token);

    public Task<AnnouncementPreview> PreviewAnnouncementAsync(PreviewAnnouncementQuery request, CancellationToken token = default) =>
        Call<AnnouncementPreview>("PreviewAnnouncement", request.RequestId, request, token);

    public Task<GameOperation> SendAnnouncementAsync(SendAnnouncementCommand request, CancellationToken token = default) =>
        Call<GameOperation>("SendAnnouncement", request.RequestId, request, token);

    public Task<GameOperation> GetGameOperationAsync(Guid operation, CancellationToken token = default)
    {
        var id = Guid.NewGuid();
        return Call<GameOperation>("GetGameOperation", id, new OperationQuery(id, operation), token);
    }

    public AgentTarget? ControlTarget => SelectedAgent?.Target;
    public bool SupportsServicePlans => _session?.SupportsServicePlans == true && OperatorId != Guid.Empty;
    public IReadOnlyList<byte>? AllowedServiceGroups => _session?.AllowedServiceGroups;
    public Guid OperatorId => _session?.OperatorId ?? Guid.Empty;
    public Uri Server { get; }

    private void RequireServicePlans()
    {
        if (!SupportsServicePlans) throw new ControlException("UpgradeRequired");
        if (ReadMonitoring().Source != MonitoringSource.Live) throw new ControlException("MonitoringStale");
    }

    public async Task<ServiceActionPlan> PreviewServiceActionAsync(ServiceActionQuery query, CancellationToken token = default)
    {
        RequireServicePlans();
        var target = ControlTarget;
        if (target != null)
        {
            var frame = ReadMonitoring();
            if (query.Agent != null && query.Agent != target ||
                !frame.Services.TryGetValue(query.ServiceId, out var service) ||
                service.Binding is not { Driver: ServiceDriver.Agent, RegisteredId: Guid registered } binding ||
                binding.NodeId != target.NodeId || !binding.Supports(query.Action) ||
                query.RegisteredId != null && query.RegisteredId != registered ||
                frame.AgentFor(service) is not { Link: AgentLink.Live } report ||
                report.ControllableIdentity != binding.ProcessIdentity || report.RegisteredId != registered)
                throw new ControlException("TargetChanged");
            query = query with { Agent = target, RegisteredId = registered };
        }
        var plan = await Call<ServiceActionPlan>("PreviewServiceAction", query.RequestId, query, token);
        if (plan.Agent != target || ControlTarget != target || target != null &&
            (plan.ServiceId != query.ServiceId || plan.Action != query.Action || plan.Enabled != query.Enabled || plan.Automatic ||
             plan.Targets.FirstOrDefault()?.Lifecycle != query.RegisteredId))
            throw new ControlException("TargetChanged");
        return plan;
    }

    public Task<Operation> ExecuteServiceActionAsync(ConfirmServiceAction command, CancellationToken token = default)
    {
        RequireServicePlans();
        return Call<Operation>("ExecuteServiceAction", command.RequestId, command, token);
    }

    // A topology resync blocks writes, but does not invalidate durable operation receipts.
    private Task<T> Read<T>(string method, Guid id, object query, CancellationToken token) where T : class
    {
        lock (_gate)
            if (!_live || _disposed != 0) throw new ControlException("Disconnected");
        return Call<T>(method, id, query, token, allowStale: true);
    }

    private Task<T> ReadReceipt<T>(string method, Guid operation, CancellationToken token) where T : class
    {
        var id = Guid.NewGuid();
        return Read<T>(method, id, new OperationQuery(id, operation), token);
    }

    public bool SupportsRealms => _session?.SupportsRealms == true;

    public bool AllowsRealmGroup(byte group)
    {
        lock (_gate)
        {
            if (_session == null) return false;
            // Group visibility can change during the session. Use the latest authorized snapshot.
            return _session.SelectedAgent != null
                ? _state?.Groups.Any(g => g.Id == group) == true
                : ((IServiceManagement)this).AllowsServiceGroup(group);
        }
    }

    public Task<RealmDirectory> GetRealmAsync(byte group, CancellationToken token = default)
    {
        if (!SupportsRealms) throw new ControlException("UpgradeRequired");
        var query = new RealmQuery(Guid.NewGuid(), group);
        return Call<RealmDirectory>(nameof(IAdminHubV2.GetRealm), query.RequestId, query, token);
    }

    public bool SupportsInstance => _session?.SupportsInstance == true;

    public bool SupportsInfrastructure => SupportsInstance;

    public Task<InstanceSnapshot> GetInstanceAsync(CancellationToken token = default) =>
        ReadDomain<InstanceSnapshot>(nameof(IAdminHubV2.GetInstance), ValidateInstance, token);

    public async Task<InstanceOverview> GetInstanceOverviewAsync(CancellationToken token = default)
    {
        if (_session?.SupportsDomainViews != true) return InstanceOverview.From(await GetInstanceAsync(token));
        return await ReadDomain<InstanceOverview>(nameof(IAdminHubV2.GetInstanceOverview), (result, target, _) =>
        {
            CheckTarget(result.Instance.InstanceId, result.Instance.EnvironmentId, result.Agent, target);
            return result;
        }, token);
    }

    public async Task<InfrastructureOverview> GetInfrastructureAsync(CancellationToken token = default)
    {
        if (_session?.SupportsDomainViews != true)
        {
            var legacy = await GetInstanceAsync(token);
            return new(legacy.Instance.EnvironmentId, legacy.Agent, legacy.CapturedAtUtc, legacy.Infrastructure);
        }
        return await ReadDomain<InfrastructureOverview>(nameof(IAdminHubV2.GetInfrastructure), (result, target, now) =>
        {
            CheckTarget(result.Agent.NodeId, result.EnvironmentId, result.Agent, target);
            return result with { Sample = result.Current(now) };
        }, token);
    }

    private async Task<T> ReadDomain<T>(string method, Func<T, AgentTarget?, DateTimeOffset, T> validate,
        CancellationToken token) where T : class
    {
        OpenedSession session;
        lock (_gate)
        {
            session = _session ?? throw new ControlException("Disconnected");
            if (!session.SupportsInstance) throw new ControlException("InstanceUnavailable");
        }
        var id = Guid.NewGuid();
        var result = await Call<T>(method, id, new Query(id), token);
        lock (_gate)
        {
            if (!_live || _gap || !ReferenceEquals(_session, session)) throw new ControlException("Disconnected");
            return validate(result, session.SelectedAgent?.Target, _monitor.Read(true).ServerNow);
        }
    }

    private static void CheckTarget(Guid node, string environment, AgentObservation agent, AgentTarget? target)
    {
        if (node == Guid.Empty || node != agent.NodeId || target != null &&
            (node != target.NodeId || environment != target.EnvironmentId || agent.ServiceId != target.ServiceId))
            throw new ControlException("TargetChanged");
    }

    internal static InstanceSnapshot ValidateInstance(InstanceSnapshot result, AgentTarget? target, DateTimeOffset now)
    {
        CheckTarget(result.Instance.InstanceId, result.Instance.EnvironmentId, result.Agent, target);
        var system = new InfrastructureOverview(result.Instance.EnvironmentId, result.Agent, result.CapturedAtUtc, result.Infrastructure);
        return result with { Infrastructure = system.Current(now) };
    }

    public bool SupportsAgentDiagnostics => _session?.SupportsAgentDiagnostics == true;

    public Task<AgentDiagnosticsPage> GetAgentDiagnosticsAsync(AgentDiagnosticsQuery query, CancellationToken token = default) =>
        SupportsAgentDiagnostics ? Call<AgentDiagnosticsPage>(nameof(IAdminHubV2.GetAgentDiagnostics), query.RequestId, query, token)
            : throw new ControlException("UpgradeRequired");

    public Task<AgentProbeItem> RequestAgentProbeAsync(AgentProbeRequest request, CancellationToken token = default) =>
        SupportsAgentDiagnostics ? Call<AgentProbeItem>(nameof(IAdminHubV2.RequestAgentProbe), request.RequestId, request, token)
            : throw new ControlException("UpgradeRequired");

    public bool SupportsServiceHistory => _session?.SupportsServiceHistory == true;
    public bool SupportsSecurity => _session?.SupportsSecurity == true;
    public Task<SecurityPage> SecurityAsync(SecurityQuery request, CancellationToken token = default) =>
        SupportsSecurity ? Call<SecurityPage>("OperatorSecurity",request.RequestId,request,token)
            : throw new ControlException("UpgradeRequired");

    public bool SupportsAuditSearch => _session?.SupportsAuditSearch == true;

    public Task<ServiceHistoryPage> ListMyServiceActionsAsync(ServiceHistoryQuery query, CancellationToken token = default)
    {
        if (!SupportsServiceHistory) throw new ControlException("UpgradeRequired");
        return Read<ServiceHistoryPage>("ListMyServiceActions", query.RequestId, query, token);
    }

    public Task<AuditSearchPage> SearchAuditAsync(AuditSearchQuery query, CancellationToken token = default)
    {
        if (!SupportsAuditSearch) throw new ControlException("UpgradeRequired");
        return Read<AuditSearchPage>("SearchAudit", query.RequestId, query, token);
    }

    public Task<ServiceActionReport> GetServiceActionReportAsync(Guid operation, CancellationToken token = default)
    {
        if (!SupportsServicePlans) throw new ControlException("UpgradeRequired");
        return ReadReceipt<ServiceActionReport>("GetServiceActionReport", operation, token);
    }

    public Task<Operation> SetAutoStartAsync(SetAutoStartCommand request, CancellationToken token = default) =>
        Call<Operation>("SetAutoStart", request.RequestId, request, token);
    public Task<Operation> ControlServiceAsync(ServiceCommand request, CancellationToken token = default) =>
        Call<Operation>("ControlService", request.RequestId, request, token);
    public Task<Operation> GetOperationAsync(Guid operation, CancellationToken token = default)
    {
        return ReadReceipt<Operation>("GetOperation", operation, token);
    }
    public Task<PreVersionPage> GetPreVersionsAsync(string? continuation = null, CancellationToken token = default)
    {
        var id = Guid.NewGuid();
        return Call<PreVersionPage>("GetPreVersions", id, new PreVersionQuery(id, continuation), token);
    }
    public Task<AuditPage> GetAuditAsync(int limit = 25, CancellationToken token = default)
    {
        var id = Guid.NewGuid();
        return Read<AuditPage>("GetAudit", id, new AuditQuery(id, limit), token);
    }
    public Task<Health> ProbeAsync(CancellationToken token = default)
    {
        var id = Guid.NewGuid();
        return Call<Health>("Probe", id, new Query(id), token);
    }

    public async IAsyncEnumerable<ClusterSnapshot> WatchAsync([EnumeratorCancellation] CancellationToken token = default)
    {
        var channel = Channel.CreateBounded<ClusterSnapshot>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        using var subscription = Events.Subscribe<SnapshotChanged>((e, _) =>
        {
            channel.Writer.TryWrite(e.Snapshot);
            return ValueTask.CompletedTask;
        });
        using var end = _stop.Token.Register(() => channel.Writer.TryComplete());
        if (LiveSnapshot is { } snapshot) yield return snapshot;
        await foreach (var item in channel.Reader.ReadAllAsync(token)) yield return item;
    }

    private void End(SessionEnd reason)
    {
        lock (_gate)
        {
            _live = false;
            if (!_closed.TrySetResult(reason)) return;
            _rotated?.TrySetCanceled();
            _diagnostics.End(reason, new IOException());
            _events.Close();
        }
        _stop.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_subscribed)
        {
            NetworkChange.NetworkAddressChanged -= NetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= NetworkChanged;
        }
        if (_session != null && _hub.State == HubConnectionState.Connected)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var id = Guid.NewGuid();
            try { await Call<ClosedSession>("CloseSession", id, new Query(id), timeout.Token, true); }
            catch { /* The disconnected session will expire after its grace period. */ }
        }
        End(SessionEnd.Disposed);
        if (_connectionLoop != null) await _connectionLoop;
        if (_watchdog != null) await _watchdog;
        if (_renewal != null) await _renewal;
        await _hub.DisposeAsync();
        _stop.Dispose();
    }
}
