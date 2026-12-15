using FourOpen.Admin.Client;

namespace FourOpen.Admin.Client.Tests;

public sealed class TransportTests
{
    [Fact]
    public async Task PairCopiesBuffersHandlesShortReadsAndDrainsBeforeEof()
    {
        var (client, server) = InMemoryTransport.CreatePair();
        await using var a = client;
        await using var b = server;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = limit.Token;
        Assert.False(a.IsConnected);
        await a.ConnectAsync(ct);
        await b.ConnectAsync(ct);
        Assert.True(a.IsConnected);
        byte[] source = [1, 2, 3];
        await a.SendAsync(source, ct);
        Array.Clear(source);
        await b.SendAsync(new byte[] { 4 }, ct);
        var buffer = new byte[2];
        Assert.Equal(1, await a.ReceiveAsync(buffer, ct));
        Assert.Equal(4, buffer[0]);
        await a.DisconnectAsync();
        Assert.False(a.IsConnected);
        Assert.Equal(2, await b.ReceiveAsync(buffer, ct));
        Assert.Equal(new byte[] { 1, 2 }, buffer);
        Assert.Equal(1, await b.ReceiveAsync(buffer, ct));
        Assert.Equal(3, buffer[0]);
        Assert.Equal(0, await b.ReceiveAsync(buffer, ct));
        Assert.False(b.IsConnected);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.ConnectAsync(ct).AsTask());
    }

    [Fact]
    public async Task BackpressureAndReadCancellationDoNotDiscardPreviouslySentBytes()
    {
        var (client, server) = InMemoryTransport.CreatePair(1);
        await using var a = client;
        await using var b = server;
        await a.ConnectAsync();
        await b.ConnectAsync();
        using var cancel = new CancellationTokenSource();
        await a.SendAsync(new byte[] { 1 });
        var blocked = a.SendAsync(new byte[] { 2 }, cancel.Token).AsTask();
        var read = a.ReceiveAsync(new byte[1], cancel.Token).AsTask();
        Assert.False(blocked.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        await a.DisposeAsync();
        var data = new byte[1];
        Assert.Equal(1, await b.ReceiveAsync(data));
        Assert.Equal(1, data[0]);
        Assert.Equal(0, await b.ReceiveAsync(data));
    }

    [Fact]
    public async Task ClosingThePeerUnblocksBothDirections()
    {
        var (client, server) = InMemoryTransport.CreatePair(1);
        await using var a = client;
        await using var b = server;
        await a.ConnectAsync();
        await b.ConnectAsync();
        await a.SendAsync(new byte[] { 1 });
        var blocked = a.SendAsync(new byte[] { 2 }).AsTask();
        var read = a.ReceiveAsync(new byte[1]).AsTask();
        await b.DisposeAsync();
        await Assert.ThrowsAsync<IOException>(() => blocked.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, await read.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task DuplicateDuringLoginIsRejectedAndCancellationReleasesTheAccount()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancel = new CancellationTokenSource();
        var (transport, server) = InMemoryTransport.CreatePair();
        await using var peer = server;
        await peer.ConnectAsync();
        int calls = 0;
        var client = new AdminClient(_ => ++calls == 1 ? transport : throw new IOException(), () => new ControlProtocol());
        var first = client.ConnectAsync(new("local"), "personal", "test".AsMemory(), cancellationToken: cancel.Token);
        await peer.ReceiveAsync(new byte[256], limit.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ConnectAsync(new("LOCAL"), "personal", "test".AsMemory()));
        Assert.Equal(1, calls);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAsync<IOException>(() => client.ConnectAsync(new("local"), "personal", "test".AsMemory()));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CancellationWhileWaitingForLoginClosesOwnedTransport()
    {
        var (client, server) = InMemoryTransport.CreatePair();
        await using var peer = server;
        await peer.ConnectAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancel = new CancellationTokenSource();
        var admin = new AdminClient(_ => client, () => new ControlProtocol());
        var login = admin.ConnectAsync(new("local"), "a", "b".AsMemory(), LoginMode.Operator, cancel.Token);
        Assert.True(await peer.ReceiveAsync(new byte[256], limit.Token) > 0);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login);
        Assert.False(client.IsConnected);
        Assert.Equal(0, await peer.ReceiveAsync(new byte[1], limit.Token));
    }
}
