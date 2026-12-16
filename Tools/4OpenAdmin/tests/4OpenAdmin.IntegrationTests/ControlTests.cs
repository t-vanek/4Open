using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using FourOpen.Admin.Client;
using Microsoft.Extensions.Logging.Abstractions;
using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core.Control;
using FourOpen.Orchestrator.Core.Net;
using FourOpen.Orchestrator.Core.Ops;

namespace FourOpen.Admin.IntegrationTests;

public sealed class ControlTests
{
    [Theory]
    [InlineData(LoginMode.Operator, "operator", AdminRole.All)]
    [InlineData(LoginMode.Operator, "observer", AdminRole.GmLevel3)]
    public async Task LoginTopologyRefreshAndSamples(LoginMode mode, string name, AdminRole role)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        await using var host = new ControlHost();
        await using var session = await new AdminClient().ConnectAsync(host.Endpoint, name, "test".AsMemory(), mode, ct);
        Assert.Equal(role, session.Info.Role);
        Assert.Equal(mode, session.Info.Mode);
        Assert.Equal(1u, session.Info.ManagerId);
        var first = session.Current;
        Assert.Equal("Svet", first.Groups[1]);
        Assert.Equal("Host", first.Machines[1]);
        Assert.Equal("World", first.ServiceTypes[3]);
        Assert.True(first.AutoStart);
        var service = Assert.Single(first.Services).Value;
        Assert.Equal(new ServiceId(0x010301), service.Id);
        Assert.Equal("München", service.Name);
        Assert.Equal(Proto.SvcRunning, service.StatusCode);
        var refreshed = await session.RefreshServicesAsync(ct);
        Assert.True(refreshed.Revision > first.Revision);
        if (role == AdminRole.All)
        {
            await using var changes = session.WatchAsync(ct).GetAsyncEnumerator();
            do { Assert.True(await changes.MoveNextAsync()); }
            while (!changes.Current.MachineSamples.ContainsKey(1));
            Assert.Equal(5.5f, changes.Current.MachineSamples[1].Network);
            Assert.Equal(0u, changes.Current.ServiceSamples[service.Id].Users);
        }
        else
        {
            Assert.Empty(refreshed.MachineSamples);
            Assert.Empty(refreshed.ServiceSamples);
        }
        await session.DisposeAsync();
        Assert.Equal(SessionEnd.Disposed, await session.Completion);
    }

    [Fact]
    public async Task ControlSamplesReachSeparateSubscribersWithoutInterferingWithRefresh()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        await using var host = new ControlHost();
        await using var session = await new AdminClient().ConnectAsync(
            host.Endpoint, "operator", "test".AsMemory(), LoginMode.Operator, ct);
        var machines = new TaskCompletionSource<MachineSampleReceived>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new TaskCompletionSource<ServiceSampleReceived>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var a = session.Events.Subscribe<MachineSampleReceived>((e, _) =>
        {
            machines.TrySetResult(e);
            return ValueTask.CompletedTask;
        });
        await using var b = session.Events.Subscribe<ServiceSampleReceived>((e, _) =>
        {
            services.TrySetResult(e);
            return ValueTask.CompletedTask;
        });
        var reply = await session.RefreshServicesAsync(ct);
        var service = await services.Task.WaitAsync(ct);
        var machine = await machines.Task.WaitAsync(ct);
        Assert.Equal(5.5f, machine.Sample.Network);
        Assert.Same(service.Sample, service.Snapshot.ServiceSamples[service.ServiceId]);
        Assert.Equal(machine.MachineId, reply.Services[service.ServiceId].MachineId);
        await session.DisposeAsync();
        await Task.WhenAll(a.Completion, b.Completion).WaitAsync(ct);
    }

    [Fact]
    public async Task OneOperatorSocketCarriesReadsWritesAndEvents()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        await using var host = new ControlHost();
        IAdminClient client = new AdminClient();
        await using var session = await client.ConnectAsync(host.Endpoint, "operator", "test".AsMemory(), cancellationToken: ct);
        var id = session.Diagnostics.SessionId;
        Assert.Equal(LoginMode.Operator, session.Info.Mode);
        Assert.True(session.Current.AutoStart);
        var update = new TaskCompletionSource<AutoStartChanged>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sub = session.Events.Subscribe<AutoStartChanged>((change, _) =>
        {
            update.TrySetResult(change);
            return ValueTask.CompletedTask;
        });
        var write = session.Requests.SendAsync(new SetAutoStartRequest(false), ct);
        var refresh = session.RefreshServicesAsync(ct);
        Assert.Equal(WriteOutcome.Observed, (await write).Outcome);
        Assert.False((await update.Task.WaitAsync(ct)).Enabled);
        Assert.False((await refresh).AutoStart);
        Assert.Equal(id, session.Diagnostics.SessionId);
        Assert.Equal(1, host.OperatorLogins);
        Assert.Equal(0, host.StatusLogins);
        Assert.Equal(1, host.Writes);
    }

    [Fact]
    public async Task LowerRoleOperatorCanReadButCannotChangeAutoStart()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        await using var host = new ControlHost();
        await using var session = await new AdminClient().ConnectAsync(host.Endpoint, "observer", "test".AsMemory(), ct);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            session.Requests.SendAsync(new SetAutoStartRequest(false), ct));
        Assert.True((await session.RefreshServicesAsync(ct)).AutoStart);
        Assert.Equal(1, host.OperatorLogins);
        Assert.Equal(0, host.StatusLogins);
        Assert.Equal(0, host.Writes);
    }

    [Fact]
    public async Task SecondTcpClientCannotDisplaceAnExistingOperatorInThisProcess()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        await using var host = new ControlHost();
        await using var session = await new AdminClient().ConnectAsync(host.Endpoint, "operator",
            "test".AsMemory(), cancellationToken: ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AdminClient().ConnectAsync(
            host.Endpoint, "OPERATOR", "test".AsMemory(), cancellationToken: ct));
        Assert.True((await session.RefreshServicesAsync(ct)).AutoStart);
        Assert.Equal(1, host.OperatorLogins);
    }

    [Fact]
    public async Task ProductionDispatcherHandlesBothQueriesDuringMonitoring()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        await using var host = new ControlHost();
        await using var session = await new AdminClient().ConnectAsync(
            host.Endpoint, "operator", "test".AsMemory(), LoginMode.Operator, ct);
        var versions = session.Requests.SendAsync(new GetPreVersionsRequest(), ct);
        var services = session.Requests.SendAsync(new GetServicesRequest(), ct);
        Assert.Empty((await versions).Files); // isolated Control has no database
        Assert.Equal(ServiceStatus.Running, Assert.Single((await services).Snapshot.Services).Value.Status);
        Assert.False(session.Completion.IsCompleted);
    }

    [Theory]
    [InlineData(LoginMode.Operator)]
    public async Task FailedLoginIsExplicit(LoginMode mode)
    {
        await using var host = new ControlHost();
        await Assert.ThrowsAsync<AuthenticationException>(() =>
            new AdminClient().ConnectAsync(host.Endpoint, "operator", "wrong".AsMemory(), mode));
    }
}

// Real TCP transport, authentication policy, dispatcher, topology and monitoring
// serializers. Only external side effects are replaced. Each test owns one socket.
internal sealed class ControlHost : IAsyncDisposable, IOperatorAuthenticator,
    IServiceController, IFileDeploy, IPlatformMonitor
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    public ControlEndpoint Endpoint { get; }
    private int _operators, _status, _writes;
    public int OperatorLogins => Volatile.Read(ref _operators);
    public int StatusLogins => Volatile.Read(ref _status);
    public int Writes => Volatile.Read(ref _writes);

    public ControlHost()
    {
        _listener.Start();
        Endpoint = new("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port);
        _loop = RunAsync(_stop.Token);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var state = new ControlState { AutoStart = true };
        var group = state.Groups[1] = new TGroup { GroupId = 1, Name = "Svet" };
        var machine = state.Machines[1] = new TMachine { MachineId = 1, Name = "Host" };
        var type = state.SvrTypes[3] = new TSvrType { Type = 3, Name = "World" };
        var id = Proto.MakeSvrId(1, 3, 1);
        state.Services[id] = new ServiceInstance
        {
            Id = id, Group = group, Machine = machine, SvrType = type,
            Name = "München", ServerId = 1, Status = Proto.SvcRunning
        };
        var control = new ControlService(state, null, NullLogger<ControlService>.Instance, this, this, this, this,
            new FourOpen.Orchestrator.Core.ControlServerOptions { LocalMachineId = 1 });
        var socket = await _listener.AcceptSocketAsync(ct);
        var connection = new PacketConnection(socket, NullLogger.Instance);
        control.OnManagerConnected(connection);
        try
        {
            await connection.RunAsync(async (peer, packet) =>
            {
                switch (PacketHeader.ReadId(packet))
                {
                    case Msg.CT_OPLOGIN_REQ: Interlocked.Increment(ref _operators); break;
                    case Msg.CT_STLOGIN_REQ: Interlocked.Increment(ref _status); break;
                    case Msg.CT_SERVICEAUTOSTART_REQ: Interlocked.Increment(ref _writes); break;
                }
                await control.DispatchAsync(peer, packet);
                if (PacketHeader.ReadId(packet) == Msg.CT_SERVICESTAT_REQ)
                    await control.OnTickAsync();
            }, ct);
        }
        finally
        {
            control.OnManagerDisconnected(connection);
            await control.StopOperationsAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try { await _loop; }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally { _stop.Dispose(); }
    }

    public Task<int> AuthenticateAsync(string id, string password, CancellationToken token) =>
        Task.FromResult(password != "test" ? 0 : id switch { "operator" => 1, "observer" => 7, _ => 0 });
    public PlatformSample? Sample(byte machineId) => new(12, 34, 5.5f);
    public uint? GetStatus(ServiceInstance svc) => null;
    public bool Start(ServiceInstance svc) => throw new NotSupportedException();
    public Task<bool> StopAsync(ServiceInstance svc, CancellationToken ct = default) => throw new NotSupportedException();
    public byte Begin(byte machineId, string fileName) => throw new NotSupportedException();
    public byte Write(ReadOnlySpan<byte> data) => throw new NotSupportedException();
    public byte End(bool cancel) => throw new NotSupportedException();
}
