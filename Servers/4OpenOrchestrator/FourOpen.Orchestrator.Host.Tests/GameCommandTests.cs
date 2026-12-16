using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core.Control;

namespace FourOpen.Orchestrator.Host.Tests;

internal static class GameCommandTests
{
    internal static async Task<Guid> Run(WebApplication app, AdminSessionV2 alice, AdminSessionV2 dana,
        Guid danaId, AdminSessionV2 restricted, CancellationToken ct)
    {
        static async Task Error(string expected, Func<Task> action) =>
            Assert.Equal(expected, (await Assert.ThrowsAsync<ControlException>(action)).Code);
        var mailbox = app.Services.GetRequiredService<ControlMailbox>();
        Task<GamePeer> Peer(byte group, byte type) => GamePeer.Connect(mailbox, group, type, ct);
        Task<ItemSearchResult> Find(AdminSessionV2 client, ushort item) =>
            client.FindItemsAsync(new(Guid.NewGuid(), 1, item, "Café"), ct);
        await Error("Forbidden", () => Find(restricted, 4));
        await Error("WorldUnavailable", () => Find(alice, 4));
        await using var world = await Peer(1, Proto.SVRGRP_WORLDSVR);
        await using var other = await Peer(3, Proto.SVRGRP_WORLDSVR);
        await using var map1 = await Peer(1, Proto.SVRGRP_MAPSVR);
        await using var map2 = await Peer(2, Proto.SVRGRP_MAPSVR);
        var first = Find(alice, 11);
        uint a = await world.Search(11, "Café", ct);
        var second = Find(dana, 12);
        uint b = await world.Search(12, "Café", ct);
        Assert.NotEqual(a, b);
        await other.Reply(a, 99, "Other", ct);
        await world.Reply(b, 12, "Second", ct);
        Assert.Equal("Second", (await second).Worlds.Single().Items.Single().Name);
        await world.Reply(a, 11, "First", ct);
        Assert.Equal(new ItemMatch(11, 3, "First"), (await first).Worlds.Single().Items.Single());
        var pending = Find(alice, 13);
        uint slow = await world.Search(13, "Café", ct);
        await alice.ProbeAsync(ct);
        Assert.False(pending.IsCompleted);
        Assert.Equal("Timeout", (await pending).Worlds.Single().Outcome);
        var empty = Find(alice, 14);
        uint current = await world.Search(14, "Café", ct);
        await world.Reply(slow, 13, "Late", ct);
        await world.Reply(current, 0, null, ct);
        Assert.Equal("EmptyUnverified", (await empty).Worlds.Single().Outcome);
        var bad = Find(dana, 15);
        await world.Reply(await world.Search(15, "Café", ct), 15, null, ct);
        Assert.Equal("Malformed", (await bad).Worlds.Single().Outcome);

        async Task<WorldItems> Exact(ushort id)
        {
            var result = alice.FindItemsAsync(new(Guid.NewGuid(), 1, id, null), ct);
            await world.ReplyWithUnnamedItems(await world.Search(id, "", ct), ct);
            return Assert.Single((await result).Worlds);
        }
        Assert.Equal(new ItemMatch(1, 3, "Named"), Assert.Single((await Exact(1)).Items));
        Assert.Equal(new ItemMatch(12080, 0, ""), Assert.Single((await Exact(12080)).Items));
        var absent = await Exact(77);
        Assert.Equal("EmptyUnverified", absent.Outcome);
        Assert.Empty(absent.Items);

        const string text = "Café 'TEST' -- MiXeD";
        Task<AnnouncementPreview> Preview(AdminSessionV2 client, byte? group, bool all, string value = text) =>
            client.PreviewAnnouncementAsync(new(Guid.NewGuid(), group, all, value), ct);
        Task<GameOperation> Send(AdminSessionV2 client, AnnouncementPreview preview, Guid? id = null) =>
            client.SendAnnouncementAsync(new(Guid.NewGuid(), id ?? Guid.NewGuid(), preview.PreviewId), ct);

        await Error("Forbidden", () => Preview(restricted, 1, false));
        await Error("InvalidRequest", () => Preview(alice, null, false));
        await Error("InvalidRequest", () => Preview(alice, 0, false));
        await Error("InvalidRequest", () => Preview(alice, 1, true));
        await Error("InvalidRequest", () => Preview(alice, 1, false, "ř"));
        await Error("InvalidRequest", () => Preview(alice, 1, false, new string('x', 1025)));
        string scope = $"GameGroups:Operators:{danaId:D}";
        app.Configuration[scope] = "1";
        await Error("Forbidden", () => Preview(dana, 2, false));
        var limited = await Preview(dana, null, true);
        Assert.Equal(1, Assert.Single(limited.Targets).GroupId);
        app.Configuration[scope] = "2";
        await Error("Forbidden", () => Send(dana, limited));
        app.Configuration[scope] = "1";
        AnnouncementPreview stale;
        await using (var original = await Peer(1, Proto.SVRGRP_RLYSVR))
            stale = await Preview(alice, 1, false);
        await using var relay = await Peer(1, Proto.SVRGRP_RLYSVR);
        Assert.Equal("TargetChanged", (await Send(alice, stale)).ReasonCode);
        var preview = await Preview(alice, null, true);
        Assert.Equal(new[] { "Relay", "Map", "Unavailable" }, preview.Targets.Select(t => t.Kind));
        await Error("PreviewExpired", () => Send(dana, preview));
        var id = Guid.NewGuid();
        var result = await Send(alice, preview, id);
        Assert.Equal("Partial", result.State);
        Assert.Equal(new[] { "Sent", "Sent", "Unavailable" }, result.Deliveries.Select(d => d.Outcome));
        var packet = new PacketWriter(Msg.CT_ANNOUNCEMENT_ACK).WriteString(text).ToArray();
        Assert.Equal(packet, await relay.Read(Msg.CT_ANNOUNCEMENT_ACK, ct));
        Assert.Equal(packet, await map2.Read(Msg.CT_ANNOUNCEMENT_ACK, ct));
        Assert.Equal(result.Deliveries, (await Send(alice, preview, id)).Deliveries);
        await Error("PreviewExpired", () => Send(alice, preview));
        await Error("OperationConflict", () => Send(alice, stale, id));
        await Error("NotFound", () => dana.GetGameOperationAsync(id, ct));
        await Error("NotFound", () => alice.GetOperationAsync(id, ct));
        var one = await Send(dana, await Preview(dana, 1, false, "Single"));
        Assert.Equal("Sent", one.State);
        Assert.Equal("Single", new PacketReader(await relay.Read(Msg.CT_ANNOUNCEMENT_ACK, ct)).ReadString());
        app.Configuration[scope] = "2";
        await Error("Forbidden", () => dana.GetGameOperationAsync(one.OperationId, ct));
        // A subsequent frame on each socket acts as a barrier for unexpected earlier announcements.
        await mailbox.ExecuteAsync(s =>
        {
            foreach (var target in s.State.Connected) target.Conn!.Send(new PacketWriter(Msg.CT_CTRLSVR_REQ).ToArray());
            return true;
        }, ct);
        foreach (var peer in new[] { map1, map2, relay }) await peer.Read(Msg.CT_CTRLSVR_REQ, ct);
        return id;
    }
}
