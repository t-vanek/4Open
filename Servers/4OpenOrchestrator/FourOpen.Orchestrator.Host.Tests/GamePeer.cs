using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core.Control;
using FourOpen.Orchestrator.Core.Net;

namespace FourOpen.Orchestrator.Host.Tests;

internal sealed class GamePeer(ControlMailbox mailbox, ServiceInstance service, TcpClient socket,
    PacketConnection connection, Task loop) : IAsyncDisposable
{
    internal static async Task<GamePeer> Connect(ControlMailbox mailbox, byte group, byte type, CancellationToken token)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
        var connection = new PacketConnection(await listener.AcceptSocketAsync(token), NullLogger.Instance);
        var service = new ServiceInstance { Id = Proto.MakeSvrId(group, type, 1), ServerId = 1,
            Group = new TGroup { GroupId = group }, SvrType = new TSvrType { Type = type } };
        await mailbox.ExecuteAsync(s =>
        {
            s.State.Services.Add(service.Id, service);
            s.OnServerConnected(connection, service);
            return true;
        }, token);
        var loop = connection.RunAsync(async (link, packet) =>
            await await mailbox.ExecuteAsync(s => s.DispatchAsync(link, packet), token), token);
        var peer = new GamePeer(mailbox, service, client, connection, loop);
        await peer.Read(Msg.CT_CTRLSVR_REQ, token);
        return peer;
    }

    internal async Task<byte[]> Read(ushort id, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            var bytes = new byte[PacketHeader.Size];
            await socket.GetStream().ReadExactlyAsync(bytes, timeout.Token);
            Array.Resize(ref bytes, PacketHeader.ReadSize(bytes));
            await socket.GetStream().ReadExactlyAsync(bytes.AsMemory(PacketHeader.Size), timeout.Token);
            if (PacketHeader.ReadId(bytes) == id) return bytes;
            Assert.NotEqual(Msg.CT_ANNOUNCEMENT_ACK, PacketHeader.ReadId(bytes));
        }
    }

    internal async Task ReportUsers(uint users, CancellationToken token)
    {
        var request = await Read(Msg.CT_SERVICEMONITOR_ACK, token);
        var poll = new PacketReader(request);
        var tick = poll.ReadUInt32();
        var report = new PacketWriter(Msg.CT_SERVICEMONITOR_REQ).WriteUInt32(tick)
            .WriteUInt32(1).WriteUInt32(users).WriteUInt32(users);
        if (service.IsWorld)
        {
            Assert.Equal(0x3150414Du, poll.ReadUInt32());
            report.WriteUInt32(0x3150414D).WriteUInt16(1).WriteByte(1).WriteUInt32(users).WriteInt64(17);
        }
        if (service.SvrType.Type == Proto.SVRGRP_LOG)
            report.WriteUInt32(Proto.LogStatisticsV1).WriteInt64(8).WriteInt64(2);
        Assert.Equal(0, poll.Remaining);
        await socket.GetStream().WriteAsync(report.ToArray(), token);
    }

    internal async Task<uint> Search(ushort item, string name, CancellationToken token)
    {
        var request = await Read(Msg.CT_ITEMFIND_REQ, token);
        uint key = new PacketReader(request).ReadUInt32();
        Assert.Equal(new PacketWriter(Msg.CT_ITEMFIND_REQ).WriteUInt32(key).WriteUInt16(item)
            .WriteString(name).ToArray(), request);
        return key;
    }

    internal ValueTask Reply(uint key, ushort item, string? name, CancellationToken token)
    {
        var ack = new PacketWriter(Msg.CT_ITEMFIND_ACK).WriteUInt16((ushort)(item == 0 ? 0 : 1)).WriteUInt32(key);
        if (item != 0 && name != null) ack.WriteUInt16(item).WriteByte(3).WriteString(name);
        return socket.GetStream().WriteAsync(ack.ToArray(), token);
    }

    internal ValueTask ReplyWithUnnamedItems(uint key, CancellationToken token)
    {
        var ack = new PacketWriter(Msg.CT_ITEMFIND_ACK).WriteUInt16(3).WriteUInt32(key)
            .WriteUInt16(12080).WriteByte(0).WriteString("")
            .WriteUInt16(1).WriteByte(3).WriteString("Named")
            .WriteUInt16(12081).WriteByte(0).WriteString("");
        return socket.GetStream().WriteAsync(ack.ToArray(), token);
    }

    public async ValueTask DisposeAsync()
    {
        connection.Close();
        socket.Dispose();
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
        await mailbox.ExecuteAsync(s =>
        {
            s.OnServerDisconnected(connection, service);
            return s.State.Services.Remove(service.Id);
        }, CancellationToken.None);
    }
}
