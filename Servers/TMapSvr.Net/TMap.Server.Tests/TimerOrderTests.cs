using TMap.Data;
using TMap.Protocol;
using TMap.Server.Map;
using Xunit;

namespace TMap.Server.Tests;

public class TimerOrderTests
{
    [Fact]
    public async Task TickExpiresStopRecoverBeforeRegeneratingAndSendingVitals()
    {
        // Same vital formulas as RecoverTests, driven through the actual one-second timer.
        var templates = new TemplateStore { Rate1st = 1 };
        templates.Formulas[8] = new FormulaRow(200, 0, 0);
        templates.Formulas[9] = new FormulaRow(10, 0, 0);
        templates.Formulas[19] = new FormulaRow(100, 0, 0);
        templates.Formulas[20] = new FormulaRow(5, 0, 0);
        templates.Classes[1] = templates.Races[1] = new StatSeed(1, 1, 1, 1, 1, 1);
        var stop = new SkillTemplate(900, 0, 0, 0, 0, 0, 1, 1, 1, 0, 0, 0, 0, 0,
            Positive: 1, MapId: 0xFFFF, Duration: 3000);
        stop.Data.Add(new SkillDataRow(3, 6, 0, BuffLayer.StatusStopRecover, 1, 0, 0, 0));
        templates.Skills[stop.Id] = stop;
        var h = new MapTestHarness(templates);
        await h.Service.OnTimerAsync();
        var ch = new Character { CharId = 9, Name = "Hurt", Class = 1, Race = 1, Hp = 50, Mp = 50 };
        var (session, channel) = await h.EnterAsync(9, 1, 1, ch.Name, preSeeded: ch);
        Assert.True(h.Service.ForceMaintain(session, ch, stop.Id, ch.CharId, 1, ch.CharId, 1, 0));
        channel.Clear();

        await h.Service.OnTimerAsync();
        await h.Service.OnTimerAsync();
        Assert.Equal(3000u, h.Service.NowMs);
        Assert.Equal((50u, 50u), (ch.Hp, ch.Mp));
        Assert.False(channel.Has(Msg.CS_HPMP_ACK));

        await h.Service.OnTimerAsync();
        Assert.Equal(4000u, h.Service.NowMs);
        Assert.Empty(ch.MaintainSkills);
        Assert.Equal((60u, 55u), (ch.Hp, ch.Mp));
        Assert.Equal(new[] { Msg.CS_SKILLEND_ACK, Msg.CS_HPMP_ACK },
            channel.Sent.Select(p => PacketHeader.ReadId(p))
                .Where(id => id is Msg.CS_SKILLEND_ACK or Msg.CS_HPMP_ACK));
    }
}
