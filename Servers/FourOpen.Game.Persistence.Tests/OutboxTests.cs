using Xunit;

namespace FourOpen.Game.Persistence.Tests;

public sealed class OutboxTests
{
    [PostgresFact]
    public async Task RescanIsBoundedPerWorldEvenWhenTwoDispatchersResume()
    {
        await using var a = await GameLab.CreateAsync();
        await using var b = await GameLab.CreateAsync();
        await using var peer = GameLab.Reopen(a.World);
        foreach (var lab in new[] { a, b })
        {
            await lab.Store.CompleteQuestAsync(lab.Actor, new(Guid.NewGuid(), lab.Run, 0, 1));
            await lab.Store.CompleteQuestAsync(lab.Actor, new(Guid.NewGuid(), lab.OtherRun, 0, 1));
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => a.Store.DeliverPendingAsync(a.World, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => a.Store.DeliverPendingAsync(a.World, 257));
        Assert.Equal(1, await a.Store.DeliverPendingAsync(a.World, limit: 1));
        const string pending = "SELECT count(*) FROM operations.outbox WHERE world_id=@world AND NOT delivered";
        const string notices = "SELECT count(*) FROM game.notifications WHERE world_id=@world";
        Assert.Equal(1L, await peer.ReadAsync<long>(pending));
        Assert.Equal(1L, await peer.ReadAsync<long>(notices));

        int[] counts = await Task.WhenAll(a.Store.DeliverPendingAsync(a.World), peer.Store.DeliverPendingAsync(a.World));
        Assert.Equal(1, counts.Sum());
        Assert.Equal(0L, await a.ReadAsync<long>(pending));
        Assert.Equal(2L, await a.ReadAsync<long>(notices));
        Assert.Equal(2L, await b.ReadAsync<long>(pending));
        Assert.Equal(0L, await b.ReadAsync<long>(notices));
    }
}
