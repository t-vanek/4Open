using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.Client.Tests;

public sealed class DispatcherTests : IAsyncLifetime
{
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(8));
    private readonly InMemoryTransport _client;
    private readonly InMemoryTransport _peer;
    private readonly Wire _reader;
    private CancellationToken Ct => _limit.Token;
    private static readonly GetPreVersionsRequest Versions = new();
    private static readonly GetServicesRequest Services = new();
    private static readonly byte[] Status = new PacketWriter(Msg.CT_SERVICESTAT_ACK).WriteUInt32(0).ToArray();
    private static readonly byte[] Files = new PacketWriter(Msg.CT_PREVERSIONTABLE_ACK)
        .WriteUInt16(1).WriteUInt32(23).WriteString("bin").WriteString("für.zip").WriteUInt32(1234).ToArray();

    public DispatcherTests()
    {
        (_client, _peer) = InMemoryTransport.CreatePair();
        _reader = new Wire(_peer, new ControlProtocol());
    }

    public Task InitializeAsync() => _peer.ConnectAsync(Ct).AsTask();

    public async Task DisposeAsync()
    {
        await _peer.DisposeAsync();
        _limit.Dispose();
    }

    private async Task<IAdminSession> OpenAsync(AdminRole role = AdminRole.Control,
        TimeSpan? timeout = null, AdminLog? log = null, TimeSpan? probe = null)
    {
        var client = new AdminClient(_ => _client, () => new ControlProtocol(), timeout) { Log = log, ProbeInterval = probe };
        var opening = client.ConnectAsync(new("local"), "op", "test".AsMemory(), cancellationToken: Ct);
        Assert.Equal(Msg.CT_OPLOGIN_REQ, PacketHeader.ReadId(await _reader.ReceiveAsync(Ct)));
        var login = new PacketWriter(Msg.CT_OPLOGIN_ACK)
            .WriteByte(0).WriteByte((byte)role).WriteUInt32(12);
        await _peer.SendAsync(login.ToArray(), Ct);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        foreach (var id in new[] { Msg.CT_GROUPLIST_ACK, Msg.CT_MACHINELIST_ACK, Msg.CT_SVRTYPELIST_ACK })
            await _peer.SendAsync(new PacketWriter(id).WriteUInt32(0).ToArray(), Ct);
        await _peer.SendAsync(new PacketWriter(Msg.CT_SERVICEAUTOSTART_ACK).WriteByte(0).ToArray(), Ct);
        await _peer.SendAsync(Status, Ct);
        return await opening;
    }

    private async Task ExpectAsync(ushort id) =>
        Assert.Equal(new PacketWriter(id).ToArray(), await _reader.ReceiveAsync(Ct));

    [Fact]
    public async Task TypedAndLegacyRefreshShareOneSnapshotAndOneWrite()
    {
        await using var session = await OpenAsync();
        var legacy = session.RefreshServicesAsync(Ct);
        var typed = session.Requests.SendAsync(new GetServicesRequest(), Ct);
        var next = session.Requests.SendAsync(Versions, Ct);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        await _peer.SendAsync(Status, Ct);
        Assert.Same(await legacy, (await typed).Snapshot);
        await ExpectAsync(Msg.CT_PREVERSIONTABLE_REQ);
        await _peer.SendAsync(Files, Ct);
        Assert.Equal(new PreVersionFile(23, "bin", "für.zip", 1234), Assert.Single((await next).Files));
        Assert.Same(session.Current, (await typed).Snapshot);
    }

    [Fact]
    public async Task WrongResponseAndBroadcastCannotCompleteQueuedOrActiveRequest()
    {
        await using var session = await OpenAsync();
        var active = session.Requests.SendAsync(Versions, Ct);
        var queued = session.Requests.SendAsync(Services, Ct);
        await ExpectAsync(Msg.CT_PREVERSIONTABLE_REQ);
        await using var observer = session.WatchAsync(Ct).GetAsyncEnumerator();
        Assert.True(await observer.MoveNextAsync());
        await _peer.SendAsync(Status, Ct);
        await _peer.SendAsync(new PacketWriter(Msg.CT_SERVICEAUTOSTART_ACK).WriteByte(1).ToArray(), Ct);
        do { Assert.True(await observer.MoveNextAsync()); } while (!observer.Current.AutoStart);
        Assert.False(active.IsCompleted);
        Assert.False(queued.IsCompleted);
        await _peer.SendAsync(Files, Ct);
        Assert.Single((await active).Files);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        await _peer.SendAsync(Status, Ct);
        Assert.Same((await queued).Snapshot, session.Current);
    }

    [Fact]
    public async Task DenialAffectsOnlyCurrentQueryAndItsWaiters()
    {
        await using var session = await OpenAsync();
        var first = session.Requests.SendAsync(Versions, Ct);
        var duplicate = session.Requests.SendAsync(new GetPreVersionsRequest(), Ct);
        var queued = session.Requests.SendAsync(Services, Ct);
        await ExpectAsync(Msg.CT_PREVERSIONTABLE_REQ);
        await _peer.SendAsync(new PacketWriter(Msg.CT_AUTHORITY_ACK).ToArray(), Ct);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => first);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => duplicate);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        await _peer.SendAsync(Status, Ct);
        await queued;
        Assert.False(session.Completion.IsCompleted);
    }

    [Theory]
    [InlineData(AdminRole.User)]
    [InlineData(AdminRole.GmLevel3)]
    public async Task ProhibitedQueriesNeverReachTransport(AdminRole role)
    {
        await using var session = await OpenAsync(role);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.Requests.SendAsync(Versions, Ct));
        var permitted = session.Requests.SendAsync(Services, Ct);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        await _peer.SendAsync(Status, Ct);
        await permitted;
    }

    private sealed record Unregistered : IRequest<ServiceListResponse>;

    [Fact]
    public async Task UnknownRequestCannotImpersonateSupportedResponseType()
    {
        await using var session = await OpenAsync();
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            session.Requests.SendAsync(new Unregistered(), Ct));
        var permitted = session.Requests.SendAsync(Versions, Ct);
        await ExpectAsync(Msg.CT_PREVERSIONTABLE_REQ);
        await _peer.SendAsync(Files, Ct);
        Assert.Single((await permitted).Files);
    }

    [Fact]
    public async Task AbandonedQueuedQueryIsSkipped()
    {
        await using var session = await OpenAsync();
        var active = session.Requests.SendAsync(Services, Ct);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        using var cancel = new CancellationTokenSource();
        var queued = session.Requests.SendAsync(Versions, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Equal(1, session.Diagnostics.Requests.Cancelled);
        Assert.Equal(1, session.Diagnostics.Requests.Pending);
        await _peer.SendAsync(Status, Ct);
        await active;
        var again = session.Requests.SendAsync(Services, Ct);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        await _peer.SendAsync(Status, Ct);
        await again;
    }

    [Fact]
    public async Task CancelAfterWriteStillConsumesTheDenialBeforeSendingAnotherQuery()
    {
        await using var session = await OpenAsync();
        using var cancel = new CancellationTokenSource();
        var active = session.Requests.SendAsync(Versions, cancel.Token);
        await ExpectAsync(Msg.CT_PREVERSIONTABLE_REQ);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        var next = session.Requests.SendAsync(Services, Ct);
        await _peer.SendAsync(new PacketWriter(Msg.CT_AUTHORITY_ACK).ToArray(), Ct);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        await _peer.SendAsync(Status, Ct);
        await next;
    }

    [Fact]
    public async Task TimeoutFailsEntireQueueAndClosesConnection()
    {
        await using var session = await OpenAsync(timeout: TimeSpan.FromSeconds(1));
        var active = session.Requests.SendAsync(Versions, Ct);
        var queued = session.Requests.SendAsync(Services, Ct);
        await ExpectAsync(Msg.CT_PREVERSIONTABLE_REQ);
        await Assert.ThrowsAsync<TimeoutException>(() => active);
        await Assert.ThrowsAsync<TimeoutException>(() => queued);
        Assert.Equal(SessionEnd.Timeout, await session.Completion.WaitAsync(Ct));
        Assert.Equal(AdminErrorCode.Timeout, session.Diagnostics.TerminalError);
        Assert.Equal(2, session.Diagnostics.Requests.Failed);
        Assert.Equal(0, session.Diagnostics.Requests.Pending);
        Assert.Equal(0, await _peer.ReceiveAsync(new byte[1], Ct));
    }

    [Fact]
    public async Task InvalidResponseTerminatesBothQueriesWithoutPublishingData()
    {
        await using var session = await OpenAsync();
        var initial = session.Current;
        var active = session.Requests.SendAsync(Versions, Ct);
        var queued = session.Requests.SendAsync(Services, Ct);
        await ExpectAsync(Msg.CT_PREVERSIONTABLE_REQ);
        await _peer.SendAsync(new PacketWriter(Msg.CT_PREVERSIONTABLE_ACK).WriteUInt16(65535).ToArray(), Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => active);
        await Assert.ThrowsAsync<InvalidDataException>(() => queued);
        Assert.Equal(SessionEnd.ProtocolError, await session.Completion.WaitAsync(Ct));
        Assert.Equal(AdminErrorCode.Protocol, session.Diagnostics.TerminalError);
        Assert.Same(initial, session.Current);
    }

    [Fact]
    public async Task LogAndCountersCorrelateOneSharedRequestWithoutLoggingItsResponse()
    {
        var entries = new List<AdminLogEntry>();
        await using var log = new AdminLog(e => { entries.Add(e); return ValueTask.CompletedTask; }, AdminLogLevel.Debug);
        await using var session = await OpenAsync(log: log);
        var before = session.Diagnostics;
        Assert.Equal(2, before.FramesSent);
        Assert.Equal(6, before.FramesReceived);
        var first = session.Requests.SendAsync(Versions, Ct);
        var second = session.Requests.SendAsync(Versions, Ct);
        await ExpectAsync(Msg.CT_PREVERSIONTABLE_REQ);
        Assert.Equal(1, session.Diagnostics.Requests.Pending);
        await _peer.SendAsync(Files, Ct);
        Assert.Same(await first, await second);
        await session.DisposeAsync();
        await session.DisposeAsync();
        await log.DisposeAsync();

        var after = session.Diagnostics;
        Assert.Equal(0, before.Requests.Accepted);
        Assert.Equal(3, after.FramesSent);
        Assert.Equal(7, after.FramesReceived);
        Assert.Equal(SessionEnd.Disposed, after.EndReason);
        Assert.Null(after.TerminalError);
        Assert.NotNull(after.EndedAt);
        Assert.True(after.Requests.LastDuration >= TimeSpan.Zero);
        Assert.Equal(new RequestStatistics(1, 1, 0, 1, 0, 0, 0, after.Requests.LastDuration), after.Requests);
        Assert.All(entries, e => Assert.Equal(before.SessionId, e.SessionId));
        Assert.Equal(AdminLogEvent.Connecting, entries.First().Event);
        Assert.Single(entries, e => e.Event == AdminLogEvent.SessionEnded);
        var requests = entries.Where(e => e.RequestId != null).ToList();
        Assert.Equal(4, requests.Count);
        Assert.All(requests, e =>
        {
            Assert.Equal(1, e.RequestId);
            Assert.Equal(AdminQuery.PreVersions, e.Query);
        });
        Assert.Equal(after.Requests.LastDuration, Assert.Single(requests,
            e => e.Event == AdminLogEvent.RequestSucceeded).Duration);
        Assert.DoesNotContain("für.zip", string.Join(" ", entries));
    }

    [Fact]
    public async Task LocalRejectionAndRemoteDenialAreDistinctAndNonTerminal()
    {
        var entries = new List<AdminLogEntry>();
        await using var log = new AdminLog(e => { entries.Add(e); return ValueTask.CompletedTask; }, AdminLogLevel.Warning);
        await using var session = await OpenAsync(AdminRole.User, log: log);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.Requests.SendAsync(Versions, Ct));
        var pending = session.RefreshServicesAsync(Ct);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        await _peer.SendAsync(new PacketWriter(Msg.CT_AUTHORITY_ACK).ToArray(), Ct);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => pending);
        Assert.Null(session.Diagnostics.TerminalError);
        Assert.False(session.Completion.IsCompleted);
        Assert.Equal(1, session.Diagnostics.Requests.Rejected);
        Assert.Equal(1, session.Diagnostics.Requests.Failed);
        await session.DisposeAsync();
        await log.DisposeAsync();
        Assert.Equal([AdminLogEvent.RequestRejected, AdminLogEvent.RequestFailed], entries.Select(e => e.Event));
        Assert.All(entries, e => Assert.Equal(AdminErrorCode.AccessDenied, e.Error));
    }

    [Fact]
    public async Task SlowLogAndThrowingHandlerCannotBlockCommunicationOrShutdown()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var log = new AdminLog(async _ =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(Ct);
        }, AdminLogLevel.Debug, 1);
        try
        {
            await using var session = await OpenAsync(log: log);
            await entered.Task.WaitAsync(Ct);
            await using var handler = session.Events.Subscribe<SnapshotChanged>((_, _) =>
                throw new Exception("sensitive callback details"));
            var refresh = session.RefreshServicesAsync(Ct);
            await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
            await _peer.SendAsync(Status, Ct);
            await refresh;
            await handler.Completion.WaitAsync(Ct);
            Assert.Equal(1, session.Diagnostics.EventsPublished);
            Assert.Equal(1, session.Diagnostics.HandlerFailures);
            Assert.True(log.DroppedCount > 0);
            await session.DisposeAsync().AsTask().WaitAsync(Ct);
        }
        finally { release.TrySetResult(); }
    }

    private async Task ExpectAutoStartAsync(bool enabled)
    {
        Assert.Equal(new PacketWriter(Msg.CT_SERVICEAUTOSTART_REQ).WriteByte(enabled ? (byte)1 : (byte)0).ToArray(),
            await _reader.ReceiveAsync(Ct));
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
    }

    private ValueTask BroadcastAsync(byte value) =>
        _peer.SendAsync(new PacketWriter(Msg.CT_SERVICEAUTOSTART_ACK).WriteByte(value).ToArray(), Ct);

    [Fact]
    public async Task WritesAreNeverSharedAndSeparateIdenticalReads()
    {
        await using var session = await OpenAsync(AdminRole.Service);
        var before = session.RefreshServicesAsync(Ct);
        var first = session.Requests.SendAsync(new SetAutoStartRequest(true), Ct);
        var second = session.Requests.SendAsync(new SetAutoStartRequest(true), Ct);
        var after = session.RefreshServicesAsync(Ct);
        Assert.Equal(4, session.Diagnostics.Requests.Pending);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        await _peer.SendAsync(Status, Ct);
        Assert.False((await before).AutoStart);
        await ExpectAutoStartAsync(true);
        await BroadcastAsync(1);
        await _peer.SendAsync(Status, Ct);
        Assert.Equal(WriteOutcome.Observed, (await first).Outcome);
        await ExpectAutoStartAsync(true);
        // The previous snapshot already matches. No new broadcast means no evidence.
        await _peer.SendAsync(Status, Ct);
        Assert.Equal(WriteOutcome.Unknown, (await second).Outcome);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        await _peer.SendAsync(Status, Ct);
        Assert.True((await after).AutoStart);
        Assert.Equal(0, session.Diagnostics.Requests.Shared);
        Assert.Equal(1, session.Diagnostics.Requests.Failed);
    }

    [Fact]
    public async Task LocalWriteDenialLeavesConnectionUsableAndSendsNothing()
    {
        await using var session = await OpenAsync(AdminRole.GmLevel1);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            session.Requests.SendAsync(new SetAutoStartRequest(true), Ct));
        var read = session.RefreshServicesAsync(Ct);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        await _peer.SendAsync(Status, Ct);
        Assert.False((await read).AutoStart);
    }

    [Fact]
    public async Task BroadcastCannotHideRemoteDenialOrCompleteNextQuery()
    {
        await using var session = await OpenAsync();
        var write = session.Requests.SendAsync(new SetAutoStartRequest(true), Ct);
        var read = session.RefreshServicesAsync(Ct);
        await ExpectAutoStartAsync(true);
        await BroadcastAsync(1);
        await _peer.SendAsync(new PacketWriter(Msg.CT_AUTHORITY_ACK).ToArray(), Ct);
        await _peer.SendAsync(Status, Ct);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => write);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        Assert.False(read.IsCompleted);
        await _peer.SendAsync(Status, Ct);
        Assert.True((await read).AutoStart);
    }

    [Fact]
    public async Task ConflictingBroadcastBeforeStatusReplyLeavesOutcomeUnknown()
    {
        await using var session = await OpenAsync();
        var write = session.Requests.SendAsync(new SetAutoStartRequest(true), Ct);
        await ExpectAutoStartAsync(true);
        await BroadcastAsync(1);
        await BroadcastAsync(0);
        await _peer.SendAsync(Status, Ct);
        Assert.Equal(WriteOutcome.Unknown, (await write).Outcome);
        Assert.False(session.Current.AutoStart);
    }

    [Fact]
    public async Task CancellationWithdrawsOnlyWritesThatHaveNotStarted()
    {
        await using var session = await OpenAsync();
        using var cancel = new CancellationTokenSource();
        var write = session.Requests.SendAsync(new SetAutoStartRequest(true), cancel.Token);
        var queued = session.Requests.SendAsync(new SetAutoStartRequest(false), cancel.Token);
        await ExpectAutoStartAsync(true);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.False(write.IsCompleted);
        await BroadcastAsync(1);
        await _peer.SendAsync(Status, Ct);
        Assert.Equal(WriteOutcome.Observed, (await write).Outcome);
        Assert.Equal(1, session.Diagnostics.Requests.Cancelled);
        var read = session.RefreshServicesAsync(Ct);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        await _peer.SendAsync(Status, Ct);
        await read;
    }

    [Fact]
    public async Task DisconnectAfterWriteDoesNotReplayOrClaimSuccess()
    {
        await using var session = await OpenAsync();
        var write = session.Requests.SendAsync(new SetAutoStartRequest(true), Ct);
        var next = session.Requests.SendAsync(new SetAutoStartRequest(false), Ct);
        await ExpectAutoStartAsync(true);
        await BroadcastAsync(1);
        await _peer.DisconnectAsync(Ct);
        Assert.Equal(WriteOutcome.Unknown, (await write).Outcome);
        await Assert.ThrowsAsync<EndOfStreamException>(() => next);
        Assert.Equal(SessionEnd.RemoteClosed, await session.Completion.WaitAsync(Ct));
        Assert.Null(session.LiveSnapshot);
        Assert.True(session.Current.AutoStart);
    }

    [Fact]
    public async Task TimeoutAfterWriteLeavesUnknownResultAndNoLiveData()
    {
        await using var session = await OpenAsync(timeout: TimeSpan.FromSeconds(1));
        var write = session.Requests.SendAsync(new SetAutoStartRequest(true), Ct);
        await ExpectAutoStartAsync(true);
        await BroadcastAsync(1);
        Assert.Equal(WriteOutcome.Unknown, (await write).Outcome);
        Assert.Equal(SessionEnd.Timeout, await session.Completion.WaitAsync(Ct));
        Assert.Equal(1, session.Diagnostics.Requests.Failed);
        Assert.Equal(0, session.Diagnostics.Requests.Pending);
        Assert.Null(session.LiveSnapshot);
        Assert.Equal(0, await _peer.ReceiveAsync(new byte[1], Ct));
    }

    [Fact]
    public async Task BusySessionDoesNotQueueProbesBehindAnOutstandingWrite()
    {
        await using var session = await OpenAsync(probe: TimeSpan.FromMilliseconds(50));
        var write = session.Requests.SendAsync(new SetAutoStartRequest(true), Ct);
        await ExpectAutoStartAsync(true);
        await Task.Delay(180, Ct);
        Assert.Equal(0, session.Diagnostics.ProbesStarted);
        Assert.Equal(1, session.Diagnostics.Requests.Pending);
        await BroadcastAsync(1);
        await _peer.SendAsync(Status, Ct);
        Assert.Equal(WriteOutcome.Observed, (await write).Outcome);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        await session.DisposeAsync().AsTask().WaitAsync(Ct);
        Assert.Equal(1, session.Diagnostics.ProbesStarted);
        Assert.Null(session.Diagnostics.ProbeDisabledBy);
        Assert.Equal(0, session.Diagnostics.Requests.Pending);
    }

    [Fact]
    public async Task RefreshBurstSharesOneReadOnEachSideOfAWrite()
    {
        await using var session = await OpenAsync();
        var before = Enumerable.Range(0, 500).Select(_ => session.RefreshServicesAsync(Ct)).ToArray();
        var change = session.Requests.SendAsync(new SetAutoStartRequest(true), Ct);
        var after = Enumerable.Range(0, 500).Select(_ => session.RefreshServicesAsync(Ct)).ToArray();
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        await _peer.SendAsync(Status, Ct);
        await ExpectAutoStartAsync(true);
        await BroadcastAsync(1);
        await _peer.SendAsync(Status, Ct);
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        await _peer.SendAsync(Status, Ct);
        Assert.All(await Task.WhenAll(before), s => Assert.False(s.AutoStart));
        Assert.Equal(WriteOutcome.Observed, (await change).Outcome);
        Assert.All(await Task.WhenAll(after), s => Assert.True(s.AutoStart));
        Assert.Equal(998, session.Diagnostics.Requests.Shared);
        Assert.Equal(3, session.Diagnostics.Requests.Succeeded);
        Assert.Equal(0, session.Diagnostics.Requests.Pending);
    }

    [Fact]
    public async Task UnansweredProbeTimesOutEvenWithLiveBroadcasts()
    {
        await using var session = await OpenAsync(timeout: TimeSpan.FromSeconds(1),
            probe: TimeSpan.FromMilliseconds(50));
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        await BroadcastAsync(1);
        Assert.Equal(SessionEnd.Timeout, await session.Completion.WaitAsync(Ct));
        Assert.Equal(1, session.Diagnostics.ProbesStarted);
        Assert.Null(session.Diagnostics.LastProbeSuccess);
        Assert.Null(session.LiveSnapshot);
    }

    [Fact]
    public async Task ProbeSharesManualReadAndDenialDisablesOnlyFutureProbes()
    {
        await using var session = await OpenAsync(probe: TimeSpan.FromMilliseconds(50));
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        var manual = session.RefreshServicesAsync(Ct);
        await _peer.SendAsync(Status, Ct);
        await manual;
        await ExpectAsync(Msg.CT_SERVICESTAT_REQ);
        Assert.NotNull(session.Diagnostics.LastProbeSuccess);
        Assert.Equal(1, session.Diagnostics.Requests.Shared);
        await _peer.SendAsync(new PacketWriter(Msg.CT_AUTHORITY_ACK).ToArray(), Ct);
        while (session.Diagnostics.ProbeDisabledBy is null) await Task.Delay(5, Ct);
        Assert.Equal(AdminErrorCode.AccessDenied, session.Diagnostics.ProbeDisabledBy);
        var query = session.Requests.SendAsync(Versions, Ct);
        await ExpectAsync(Msg.CT_PREVERSIONTABLE_REQ);
        await _peer.SendAsync(Files, Ct);
        await query;
        Assert.False(session.Completion.IsCompleted);
    }

    [Fact]
    public async Task DisconnectFailsAllWaiters()
    {
        await using var session = await OpenAsync();
        var active = session.Requests.SendAsync(Versions, Ct);
        var queued = session.Requests.SendAsync(Services, Ct);
        await ExpectAsync(Msg.CT_PREVERSIONTABLE_REQ);
        await _peer.DisconnectAsync(Ct);
        await Assert.ThrowsAsync<EndOfStreamException>(() => active);
        await Assert.ThrowsAsync<EndOfStreamException>(() => queued);
        Assert.Equal(SessionEnd.RemoteClosed, await session.Completion.WaitAsync(Ct));
    }
}
