using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core.Control;
using FourOpen.Orchestrator.Core.Net;
using Xunit;

namespace FourOpen.Orchestrator.Core.Tests;

public class MonitorLinkTests
{
    [Theory]
    [InlineData("legacy")]
    [InlineData("version")]
    [InlineData("short")]
    [InlineData("duplicate")]
    [InlineData("excess")]
    [InlineData("trailing")]
    [InlineData("sessions")]
    [InlineData("reused")]
    [InlineData("invalid")]
    public async Task MissingOrInvalidListNeverReusesAnEarlierRegistration(string variant)
    {
        await using var host = new ControlHarness();
        var control = host.Service;
        var service = new ServiceInstance { Id = 66305, SvrType = new() { Type = Proto.SVRGRP_WORLDSVR } };
        control.State.Services.Add(service.Id, service);
        await using var link = new PacketConnection(new Socket(AddressFamily.InterNetwork, SocketType.Stream,
            ProtocolType.Tcp), NullLogger.Instance);
        control.OnServerConnected(link, service);
        PacketWriter Report(uint sessions = 2) => new PacketWriter(Msg.CT_SERVICEMONITOR_REQ)
            .WriteUInt32(0).WriteUInt32(sessions).WriteUInt32(5).WriteUInt32(8);
        var valid = Report().WriteUInt32(0x3150414D).WriteUInt16(2).WriteByte(1).WriteUInt32(0).WriteInt64(8)
            .WriteByte(2).WriteUInt32(5).WriteInt64(9);
        await control.DispatchAsync(link, valid.ToArray());
        Assert.Equal(0u, service.RegisteredMaps![1].Players);
        Assert.Equal(5u, service.RegisteredMaps[2].Players);
        Assert.Equal(9L, service.RegisteredMaps[2].Generation);

        Assert.Null(service.RegisteredMaps[1].Channels);
        var extended = Report().WriteUInt32(Proto.MapChannelsV1).WriteUInt16(1)
            .WriteByte(1).WriteUInt32(5).WriteInt64(8);
        for (int i = 0; i < 32; i++) extended.WriteByte((byte)(i == 31 ? 128 : i == 0 ? 3 : 0));
        await control.DispatchAsync(link, extended.ToArray());
        Assert.Equal(new byte[] { 0, 1, 255 }, service.RegisteredMaps![1].Channels);

        var report = variant switch
        {
            "legacy" => Report(),
            "version" => Report().WriteUInt32(0x3250414D).WriteUInt16(0),
            "short" => Report().WriteUInt32(0x3150414D).WriteUInt16(1).WriteByte(2),
            "duplicate" => Report().WriteUInt32(0x3150414D).WriteUInt16(2).WriteByte(2).WriteUInt32(0).WriteInt64(8)
                .WriteByte(2).WriteUInt32(5).WriteInt64(9),
            "reused" => Report().WriteUInt32(0x3150414D).WriteUInt16(2).WriteByte(1).WriteUInt32(0).WriteInt64(8)
                .WriteByte(2).WriteUInt32(5).WriteInt64(8),
            "invalid" => Report().WriteUInt32(0x3150414D).WriteUInt16(1).WriteByte(1).WriteUInt32(1).WriteInt64(0),
            "excess" => Report().WriteUInt32(0x3150414D).WriteUInt16(1).WriteByte(2).WriteUInt32(6).WriteInt64(9),
            "sessions" => Report(0).WriteUInt32(0x3150414D).WriteUInt16(1).WriteByte(1).WriteUInt32(0).WriteInt64(9),
            _ => Report().WriteUInt32(0x3150414D).WriteUInt16(0).WriteByte(1)
        };
        await control.DispatchAsync(link, report.ToArray());
        Assert.Null(service.RegisteredMaps);
        Assert.Equal(5u, service.Users);
        await control.DispatchAsync(link, Report(0).WriteUInt32(0x3150414D).WriteUInt16(0).ToArray());
        Assert.Empty(service.RegisteredMaps!);
        control.OnServerDisconnected(link, service);
        Assert.Null(service.RegisteredMaps);
    }

    [Fact]
    public async Task ReplacedLinkCannotPublishOrDisconnectTheCurrentLink()
    {
        await using var host = new ControlHarness();
        var control = host.Service;
        var service = new ServiceInstance { Id = 66562, LinkGeneration = 6 };
        control.State.Services.Add(service.Id, service);
        static PacketConnection Link() => new(new Socket(AddressFamily.InterNetwork, SocketType.Stream,
            ProtocolType.Tcp), NullLogger.Instance);
        static byte[] Report(uint users) => new PacketWriter(Msg.CT_SERVICEMONITOR_REQ)
            .WriteUInt32(0).WriteUInt32(1).WriteUInt32(users).WriteUInt32(0).ToArray();
        await using var first = Link();
        await using var next = Link();
        control.OnServerConnected(first, service);
        await control.DispatchAsync(first, Report(128));
        Assert.Equal(7L, service.SampleGeneration);
        Assert.NotNull(service.ReceivedAt);
        control.OnServerConnected(next, service);
        await control.DispatchAsync(first, Report(300));
        control.OnServerDisconnected(first, service);
        Assert.Equal(8L, service.LinkGeneration);
        Assert.NotNull(service.ConnectedAtUtc);
        Assert.Null(service.ReceivedAt);
        Assert.Null(service.SampleGeneration);
        Assert.Equal(128u, service.MaxUser);
        await control.DispatchAsync(next, Report(0));
        Assert.Equal(8L, service.SampleGeneration);
        Assert.NotNull(service.ReceivedAt);
        Assert.Equal(0u, service.Users);
        control.OnServerDisconnected(next, service);
        Assert.Null(service.ConnectedAtUtc);
    }
}
