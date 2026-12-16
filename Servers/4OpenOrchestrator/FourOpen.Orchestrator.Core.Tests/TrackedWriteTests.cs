using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core.Net;
using Xunit;

namespace FourOpen.Orchestrator.Core.Tests;

public sealed class TrackedWriteTests
{
    [Fact]
    public async Task RechecksPermissionAndCancellationAfterQueueing()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = new TcpClient();
        await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, limit.Token);
        await using var connection = new PacketConnection(await listener.AcceptSocketAsync(limit.Token), NullLogger.Instance);
        var packet = new PacketWriter(Msg.CT_ANNOUNCEMENT_ACK).WriteString("Test").ToArray();
        bool allowed = true;
        var revoked = connection.WriteTracked(packet, limit.Token, () => allowed);
        using var expiry = new CancellationTokenSource();
        var expired = connection.WriteTracked(packet, expiry.Token);
        var barrier = new PacketWriter(Msg.CT_CTRLSVR_REQ).ToArray();
        var sent = connection.WriteTracked(barrier, limit.Token);
        Assert.False(sent.IsCompleted);
        allowed = false;
        expiry.Cancel();
        var loop = connection.RunAsync((_, _) => ValueTask.CompletedTask, limit.Token);
        Assert.Equal(PacketWriteOutcome.NotSent, await revoked.WaitAsync(limit.Token));
        Assert.Equal(PacketWriteOutcome.NotSent, await expired.WaitAsync(limit.Token));
        Assert.Equal(PacketWriteOutcome.Sent, await sent.WaitAsync(limit.Token));
        var bytes = new byte[barrier.Length];
        await peer.GetStream().ReadExactlyAsync(bytes, limit.Token);
        Assert.Equal(barrier, bytes);
        connection.Close();
        await loop.WaitAsync(limit.Token);
        Assert.Equal(PacketWriteOutcome.NotSent, await connection.WriteTracked(packet, limit.Token));
    }
}
