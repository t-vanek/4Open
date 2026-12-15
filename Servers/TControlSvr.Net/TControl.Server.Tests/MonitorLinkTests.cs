using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using TControl.Protocol;
using TControl.Server.Control;
using TControl.Server.Net;
using Xunit;

namespace TControl.Server.Tests;

public class MonitorLinkTests
{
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
