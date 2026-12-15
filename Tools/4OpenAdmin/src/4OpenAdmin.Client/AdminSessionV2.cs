using Microsoft.Extensions.DependencyInjection;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using FourOpen.Control.Contracts.V2;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;

namespace FourOpen.Admin.Client;

public sealed class ControlException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>One authenticated WebSocket. A command is never replayed by the reconnect loop.</summary>
public sealed class AdminSessionV2 : IGameAdminSession
{
    private readonly HubConnection _hub;
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource<SessionEnd> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DiagnosticsState _diagnostics = new();
    private readonly SessionEvents _events;
    private readonly CancellationTokenSource _stop = new();
    private OpenedSession? _session;
    private Snapshot? _state;
    private bool _live;
    private int _disposed;
    private Task? _renewal;
    private TaskCompletionSource? _cycling;
    private long _revision, _success, _failed;
    private int _pending;

    public IEventStream Events => _events;
    public Task<SessionEnd> Completion => _closed.Task;
    public ClusterSnapshot? LiveSnapshot { get { lock (_gate) return _live ? Current : null; } }
    public ClusterSnapshot Current { get; private set; } = null!;
    public Snapshot State { get { lock (_gate) return _state ?? throw new InvalidOperationException(); } }
    public IReadOnlyList<string> Permissions => _session?.Permissions ?? [];
    public long Generation => _session?.Generation ?? 0;
    public SessionDiagnostics Diagnostics => _diagnostics.Snapshot(new(_success + _failed + _pending,
        0, 0, _success, _failed, 0, _pending, null));

    public static async Task<AdminSessionV2> SignInAsync(Uri server, CancellationToken token = default)
    {
        var grant = await BrowserLogin.AuthorizeAsync(server, token);
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
        return await ConnectWithRenewal(server, grant, client, null, token);
    }

    internal static async Task<AdminSessionV2> ConnectWithRenewal(Uri server, BrowserLogin.Grant grant,
        HttpClient client, Action<HttpConnectionOptions>? configure, CancellationToken token)
    {
        try
        {
            var session = await ConnectAsync(server, () => Task.FromResult<string?>(grant.Access), configure, token);
            session._renewal = session.Renew(client, server, () => grant, value => grant = value);
            return session;
        }
        catch { client.Dispose(); throw; }
    }

    private async Task Renew(HttpClient client, Uri server, Func<BrowserLogin.Grant> current, Action<BrowserLogin.Grant> update)
    {
        using (client)
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    await Task.Delay(current().Lifetime * 0.85, _stop.Token);
                    var next = await BrowserLogin.RefreshAsync(client, server, current(), _stop.Token);
                    update(next);
                    await CycleConnection(_stop.Token);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch { End(SessionEnd.TransportError); await _hub.StopAsync(); }
        }
    }

    internal async Task CycleConnection(CancellationToken token)
    {
        // The WebSocket principal is fixed at handshake. Release the old transport before opening another.
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_live || _disposed != 0) return;
            _live = false;
            _cycling = closed;
        }
        try
        {
            var id = Guid.NewGuid();
            while (Volatile.Read(ref _pending) > 0) await Task.Delay(20, token);
            await Call<ClosedSession>("SuspendSession", id, new Query(id), token, true);
            await _hub.StopAsync(token);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        finally { lock (_gate) _cycling = null; }
        await _hub.StartAsync(token);
        await Open(token);
    }

    public static Task<AdminSessionV2> ConnectAsync(Uri server, Func<Task<string?>> accessToken,
        CancellationToken token = default) => ConnectAsync(server, accessToken, null, token);

    public static Task<AdminSessionV2> ConnectAsync(Uri server, Func<Task<string?>> accessToken,
        bool messagePack, CancellationToken token = default) => ConnectAsync(server, accessToken, null, token, messagePack);

    internal static async Task<AdminSessionV2> ConnectAsync(Uri server, Func<Task<string?>> accessToken,
        Action<HttpConnectionOptions>? configure, CancellationToken token, bool messagePack = true)
    {
        var session = new AdminSessionV2(server, accessToken, configure, messagePack);
        try
        {
            await session._hub.StartAsync(token);
            await session.Open(token);
            return session;
        }
        catch { await session.DisposeAsync(); throw; }
    }

    private AdminSessionV2(Uri server, Func<Task<string?>> accessToken, Action<HttpConnectionOptions>? configure, bool messagePack)
    {
        _events = new(_diagnostics);
        var builder = new HubConnectionBuilder().WithUrl(BrowserLogin.Endpoint(server, "/admin/v2"), o =>
        {
            o.Transports = HttpTransportType.WebSockets;
            o.SkipNegotiation = true;
            o.AccessTokenProvider = accessToken;
            configure?.Invoke(o);
        }).WithAutomaticReconnect(new[] { 500, 1500, 3000, 6000 }
            .Select(ms => TimeSpan.FromMilliseconds(ms + Random.Shared.Next(250))).ToArray());
        if (messagePack) builder.AddMessagePackProtocol();
        _hub = builder.Build();
        _hub.Reconnecting += _ => { lock (_gate) _live = false; return Task.CompletedTask; };
        _hub.Reconnected += async _ =>
        {
            try { await Open(_stop.Token); }
            catch { End(SessionEnd.TransportError); await _hub.StopAsync(); }
        };
        _hub.Closed += _ =>
        {
            lock (_gate)
                if (_cycling?.TrySetResult() == true) return Task.CompletedTask;
            End(SessionEnd.RemoteClosed);
            return Task.CompletedTask;
        };
        _hub.On<AutoStartChange>("AutoStartChanged", e => Change(e.Cursor, s => s with { AutoStart = e.Setting }));
        _hub.On<ServiceChange>("ServiceChanged", e => Change(e.Cursor, s => s with
        {
            Services = s.Services.Select(item => item.Id == e.Service.Id ? e.Service : item).ToArray()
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

    private async Task Open(CancellationToken token)
    {
        var id = Guid.NewGuid();
        var opened = await Call<OpenedSession>("OpenSession", id,
            new OpenSessionRequest(id, 2, _session?.SessionId, _session?.ResumeProof), token, true);
        lock (_gate)
        {
            _session = opened;
            Publish(opened.InitialState);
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
        lock (_gate) _live = false;
        try { await RefreshServicesAsync(_stop.Token); }
        catch { End(SessionEnd.ProtocolError); await _hub.StopAsync(); }
    }

    private void Publish(Snapshot state)
    {
        var previous = _state;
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

    public async Task<ClusterSnapshot> RefreshServicesAsync(CancellationToken token = default)
    {
        var id = Guid.NewGuid();
        var snapshot = await Call<Snapshot>("GetSnapshot", id, new Query(id), token, true);
        lock (_gate)
        {
            if (_state == null || snapshot.Cursor.ServerEpoch != _state.Cursor.ServerEpoch ||
                snapshot.Cursor.Sequence >= _state.Cursor.Sequence) Publish(snapshot);
            _live = !Completion.IsCompleted && _hub.State == HubConnectionState.Connected;
            return Current;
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

    public Task<Operation> SetAutoStartAsync(SetAutoStartCommand request, CancellationToken token = default) =>
        Call<Operation>("SetAutoStart", request.RequestId, request, token);
    public Task<Operation> ControlServiceAsync(ServiceCommand request, CancellationToken token = default) =>
        Call<Operation>("ControlService", request.RequestId, request, token);
    public Task<Operation> GetOperationAsync(Guid operation, CancellationToken token = default)
    {
        var id = Guid.NewGuid();
        return Call<Operation>("GetOperation", id, new OperationQuery(id, operation), token);
    }
    public Task<PreVersionPage> GetPreVersionsAsync(string? continuation = null, CancellationToken token = default)
    {
        var id = Guid.NewGuid();
        return Call<PreVersionPage>("GetPreVersions", id, new PreVersionQuery(id, continuation), token);
    }
    public Task<AuditPage> GetAuditAsync(int limit = 25, CancellationToken token = default)
    {
        var id = Guid.NewGuid();
        return Call<AuditPage>("GetAudit", id, new AuditQuery(id, limit), token);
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
            _diagnostics.End(reason, new IOException());
            _events.Close();
        }
        _stop.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_session != null && _hub.State == HubConnectionState.Connected)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var id = Guid.NewGuid();
            try { await Call<ClosedSession>("CloseSession", id, new Query(id), timeout.Token, true); }
            catch { /* The disconnected session will expire after its grace period. */ }
        }
        End(SessionEnd.Disposed);
        if (_renewal != null) await _renewal;
        await _hub.DisposeAsync();
        _stop.Dispose();
    }
}
