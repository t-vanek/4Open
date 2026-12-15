using System.Security.Authentication;
using FourOpen.Admin.Client;

namespace FourOpen.Admin.Client.Tests;

public sealed class DiagnosticsTests
{
    [Fact]
    public void ClassifierSeparatesAuthenticationProtocolEofAndTransportErrors()
    {
        Assert.Equal(AdminErrorCode.AuthenticationFailed, AdminErrors.Classify(new AuthenticationException()));
        Assert.Equal(AdminErrorCode.Protocol, AdminErrors.Classify(new InvalidDataException()));
        Assert.Equal(AdminErrorCode.RemoteClosed, AdminErrors.Classify(new EndOfStreamException()));
        Assert.Equal(AdminErrorCode.Transport, AdminErrors.Classify(new IOException()));
        Assert.Equal(AdminErrorCode.Disposed, AdminErrors.Classify(new ObjectDisposedException("secret")));
        Assert.Equal(AdminErrorCode.Unsupported, AdminErrors.Classify(new NotSupportedException()));
        Assert.Equal(AdminErrorCode.Unexpected, AdminErrors.Classify(new Exception("secret")));
        Assert.All(Enum.GetValues<AdminErrorCode>(), code => Assert.NotEmpty(AdminErrors.Describe(code)));
    }

    [Fact]
    public async Task CleanupFailureCannotReplaceConnectionErrorOrLeakDetails()
    {
        var entries = new List<AdminLogEntry>();
        await using var log = new AdminLog(entry => { entries.Add(entry); return ValueTask.CompletedTask; });
        var client = new AdminClient(_ => new BrokenTransport(), () => new ControlProtocol()) { Log = log };
        var error = await Assert.ThrowsAsync<IOException>(() => client.ConnectAsync(
            new("private-host"), "private-name", "private-password".AsMemory(), LoginMode.Operator));
        Assert.Equal("private-connect", error.Message);
        await log.DisposeAsync();
        Assert.Equal([AdminLogEvent.Connecting, AdminLogEvent.ConnectionFailed, AdminLogEvent.CleanupFailed],
            entries.Select(e => e.Event));
        Assert.Equal(AdminErrorCode.Transport, entries[1].Error);
        Assert.Equal(AdminErrorCode.Unexpected, entries[2].Error);
        Assert.DoesNotContain("private-", string.Join(" ", entries) + AdminErrors.Describe(entries[1].Error!.Value));
    }

    private sealed class BrokenTransport : ITransport
    {
        public bool IsConnected => false;
        public ValueTask ConnectAsync(CancellationToken ct) => throw new IOException("private-connect");
        public ValueTask DisposeAsync() => throw new Exception("private-cleanup");
        public ValueTask DisconnectAsync(CancellationToken ct) => throw new NotSupportedException();
        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<int> ReceiveAsync(Memory<byte> data, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task SinkCanStopItsOwnLogAcrossAnAwait()
    {
        AdminLog? log = null;
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        log = new AdminLog(async _ =>
        {
            await Task.Yield();
            await log!.DisposeAsync();
            stopped.SetResult();
        });
        var id = Guid.NewGuid();
        log.Emit(id, AdminLogLevel.Information, AdminLogEvent.Connecting);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await log.DisposeAsync();
        log.Emit(id, AdminLogLevel.Information, AdminLogEvent.SessionReady);
        Assert.Equal(1, log.DroppedCount);
        Assert.Equal(0, log.WriteFailures);
    }

    [Fact]
    public async Task FailingSinkIsIsolatedAndLaterEntriesStillReachIt()
    {
        var entries = new List<AdminLogEntry>();
        await using var log = new AdminLog(entry =>
        {
            if (entry.Event == AdminLogEvent.Connecting) throw new IOException();
            entries.Add(entry);
            return ValueTask.CompletedTask;
        });
        var client = new AdminClient { Log = log };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.ConnectAsync(
            new("local", 0), "op", "password".AsMemory(), LoginMode.Operator));
        await log.DisposeAsync();
        Assert.Equal(1, log.WriteFailures);
        Assert.Equal(0, log.DroppedCount);
        Assert.Equal(AdminErrorCode.InvalidInput, Assert.Single(entries).Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InitializationDeadlineIsDistinctFromCallerCancellation(bool cancel)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var (transport, server) = InMemoryTransport.CreatePair();
        await using var peer = server;
        await peer.ConnectAsync(limit.Token);
        var entries = new List<AdminLogEntry>();
        await using var log = new AdminLog(e => { entries.Add(e); return ValueTask.CompletedTask; });
        var client = new AdminClient(_ => transport, () => new ControlProtocol(),
            TimeSpan.FromSeconds(cancel ? 4 : 1)) { Log = log };
        var opening = client.ConnectAsync(new("local"), "op", "password".AsMemory(), LoginMode.Operator, caller.Token);
        await peer.ReceiveAsync(new byte[64], limit.Token);
        if (cancel)
        {
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        }
        else await Assert.ThrowsAsync<TimeoutException>(() => opening);
        await log.DisposeAsync();
        var failure = Assert.Single(entries, e => e.Event == AdminLogEvent.ConnectionFailed);
        Assert.Equal(cancel ? AdminErrorCode.Cancelled : AdminErrorCode.Timeout, failure.Error);
        Assert.Equal(cancel ? AdminLogLevel.Information : AdminLogLevel.Error, failure.Level);
        Assert.NotNull(failure.Duration);
    }

    [Fact]
    public async Task HandlerErrorsAreSanitizedAndCountedOnce()
    {
        var entries = new List<AdminLogEntry>();
        await using var log = new AdminLog(e => { entries.Add(e); return ValueTask.CompletedTask; });
        var state = new DiagnosticsState(log);
        var hub = new SessionEvents(state);
        await using var bad = hub.Subscribe<PrivateEvent>((_, _) => throw new IOException("private-message"));
        hub.Publish(new PrivateEvent("private-payload"));
        await bad.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await log.DisposeAsync();
        Assert.Equal(1, state.HandlerFailures);
        Assert.Equal(AdminErrorCode.Handler, Assert.Single(entries).Error);
        Assert.DoesNotContain("private-", entries.Single().ToString());
        Assert.IsType<IOException>(bad.Error);
    }

    private sealed record PrivateEvent(string Value) : IAdminEvent;
}
