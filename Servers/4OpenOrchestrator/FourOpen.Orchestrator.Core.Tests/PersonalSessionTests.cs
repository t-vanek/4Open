using FourOpen.Orchestrator.Protocol;
using Xunit;

namespace FourOpen.Orchestrator.Core.Tests;

public class PersonalSessionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateLoginCannotEvictOriginal(bool statusTool)
    {
        await using var host = new ControlHarness();
        using var first = await host.ConnectAsync();
        first.Send(new PacketWriter(Msg.CT_OPLOGIN_REQ).WriteString("operator").WriteString("correct"));
        Assert.Equal(0, new PacketReader(first.ReceiveUntil(Msg.CT_OPLOGIN_ACK, ControlHarness.Timeout)).ReadByte());
        using var duplicate = await host.ConnectAsync();
        duplicate.Send(new PacketWriter(statusTool ? Msg.CT_STLOGIN_REQ : Msg.CT_OPLOGIN_REQ)
            .WriteString("OPERATOR").WriteString("correct"));
        Assert.NotEqual(0, new PacketReader(duplicate.ReceiveUntil(
            statusTool ? Msg.CT_STLOGIN_ACK : Msg.CT_OPLOGIN_ACK, ControlHarness.Timeout)).ReadByte());
        first.Send(new PacketWriter(Msg.CT_SERVICESTAT_REQ));
        Assert.Equal(Msg.CT_SERVICESTAT_ACK, PacketHeader.ReadId(first.ReceiveUntil(Msg.CT_SERVICESTAT_ACK, ControlHarness.Timeout)));
        Assert.Single(host.Service.State.Managers);
    }
}
