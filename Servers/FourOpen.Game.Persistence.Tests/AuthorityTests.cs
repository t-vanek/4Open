using Npgsql;
using Xunit;

namespace FourOpen.Game.Persistence.Tests;

public sealed class AuthorityTests
{
    // Safety bound for blocked connections. The server's lock graph determines when to proceed.
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(30);
    private static TradeCommand Trade(GameLab lab) => new(Guid.NewGuid(), lab.Agreement, 2, 417, 2, 30, 1, 1);
    private static QuestCommand Quest(GameLab lab) => new(Guid.NewGuid(), lab.Run, 0, 1);

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiptReaderWaitsForThisOperationToCommitOrRollBack(bool rollback)
    {
        await using var lab = await GameLab.CreateAsync();
        using var limit = new CancellationTokenSource(Watchdog);
        var token = limit.Token;
        using var gate = new CommitGate(lab, token, rollback);
        var cmd = Quest(lab);
        var writer = Task.Run(() => gate.Store.CompleteQuestAsync(lab.Actor, cmd, token), token);
        Task<GameReceipt?> reader;
        try
        {
            await gate.WaitForWriter(writer, token);
            int owner = await SeeOperationLock(lab, cmd.OperationId, writer, token);
            Assert.Equal(0L, await lab.ReadAsync<long>("select count(*) from operations.receipts where world_id=@world"));
            reader = lab.Store.GetOperationAsync(lab.Actor, cmd.OperationId, token);
            int waiter = await SeeOperationLock(lab, cmd.OperationId, reader, token, blockedBy: owner, granted: false);
            Assert.NotEqual(owner, waiter);
            Assert.Null(await lab.Store.GetOperationAsync(lab.Actor, Guid.NewGuid(), token));
            Assert.False(reader.IsCompleted);
        }
        finally { gate.Release(); }

        if (rollback)
        {
            await Assert.ThrowsAsync<IOException>(() => writer);
            Assert.Null(await reader);
            await AssertNoEffects(lab);
        }
        else
        {
            var receipt = await writer;
            Assert.Equal(cmd.OperationId, receipt.OperationId);
            Assert.Equal(receipt, await reader);
            Assert.Equal(receipt.MailId, await lab.ReadAsync<Guid>(
                "select mail_id from game.mail where world_id=@world and run_id=@run"));
        }
    }

    [PostgresFact]
    public async Task AuthorityExpiringAfterTheLastWriteRollsBackTheWholeExchange()
    {
        await using var lab = await GameLab.CreateAsync();
        using var limit = new CancellationTokenSource(Watchdog);
        var token = limit.Token;
        var cmd = Trade(lab);
        // Warm the database context before starting the short lease.
        Assert.Null(await lab.Store.GetOperationAsync(lab.Actor, cmd.OperationId, token));
        using var gate = new CommitGate(lab, token);
        await lab.ExecuteAsync("""
            update runtime.authority set valid_until=clock_timestamp()+interval '3 seconds'
            where world_id=@world
            """);
        var writer = Task.Run(() => gate.Store.CommitTradeAsync(lab.Actor, cmd, token), token);
        try
        {
            await gate.WaitForWriter(writer, token);
            await SeeOperationLock(lab, cmd.OperationId, writer, token);
            // The writer holds FOR SHARE. Observe both sides of the actual database deadline
            // while that transaction remains stopped at the commit gate.
            Assert.True(await lab.ReadAsync<bool>(
                "select active and valid_until>clock_timestamp() from runtime.authority where world_id=@world"));
            await lab.ExecuteAsync("select pg_sleep_until(valid_until) from runtime.authority where world_id=@world");
            Assert.True(await lab.ReadAsync<bool>(
                "select active and valid_until<=clock_timestamp() from runtime.authority where world_id=@world"));
        }
        finally { gate.Release(); }

        await Assert.ThrowsAsync<GameRuleException>(() => writer);
        await AssertNoEffects(lab);
        Assert.True(await lab.ReadAsync<bool>("""
            select count(*)=2 and bool_and(inventory_version=1 and coins=character_id*100)
            from game.players where world_id=@world and character_id in (1,2)
            """));
        Assert.True(await lab.ReadAsync<bool>(
            "select owner_id=1 and slot=0 and version=1 from economy.items where world_id=@world and item_id=417"));
        Assert.False(await lab.ReadAsync<bool>(
            "select consumed from economy.trade_agreements where world_id=@world and agreement_id=@agreement"));
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuestReadsEligibilityAfterTheAdminRowLockIsReleased(bool revoke)
    {
        await using var lab = await GameLab.CreateAsync();
        using var limit = new CancellationTokenSource(Watchdog);
        var token = limit.Token;
        await using var admin = await lab.Source.OpenConnectionAsync(token);
        await using var transaction = await admin.BeginTransactionAsync(token);
        // Deliberately keep version 1. A version-only optimistic update would grant revoked loot.
        await using var withdrawal = new NpgsqlCommand("""
            update game.quest_runs set eligible=false where world_id=@world and run_id=@run
            """, admin, transaction);
        withdrawal.Parameters.AddWithValue("world", lab.World);
        withdrawal.Parameters.AddWithValue("run", lab.Run);
        Assert.Equal(1, await withdrawal.ExecuteNonQueryAsync(token));

        var cmd = Quest(lab);
        var completion = lab.Store.CompleteQuestAsync(lab.Actor, cmd, token);
        await SeeOperationLock(lab, cmd.OperationId, completion, token, blockedBy: admin.ProcessID);
        if (revoke)
        {
            await transaction.CommitAsync(token);
            await Assert.ThrowsAsync<GameRuleException>(() => completion);
            await AssertNoEffects(lab);
            Assert.True(await lab.ReadAsync<bool>("""
                select not eligible and not completed and version=1
                from game.quest_runs where world_id=@world and run_id=@run
                """));
        }
        else
        {
            await transaction.RollbackAsync(token);
            var receipt = await completion;
            Assert.Equal(cmd.OperationId, receipt.OperationId);
            Assert.Equal(receipt.MailId, await lab.ReadAsync<Guid>(
                "select mail_id from game.mail where world_id=@world and run_id=@run and receiver_id=1"));
        }
    }

    [PostgresFact]
    public async Task TradeHoldingBothPlayersCanWaitForAQuestOnTheSameStreamWithoutADeadlock()
    {
        await using var lab = await GameLab.CreateAsync();
        using var limit = new CancellationTokenSource(Watchdog);
        var token = limit.Token;
        await using var blocker = await lab.Source.OpenConnectionAsync(token);
        await using var transaction = await blocker.BeginTransactionAsync(token);
        await using var hold = new NpgsqlCommand("""
            select true from economy.trade_agreements
            where world_id=@world and agreement_id=@agreement for update
            """, blocker, transaction);
        hold.Parameters.AddWithValue("world", lab.World);
        hold.Parameters.AddWithValue("agreement", lab.Agreement);
        Assert.True(await hold.ExecuteScalarAsync(token) is true);

        var trade = Trade(lab);
        var quest = Quest(lab);
        var sale = lab.Store.CommitTradeAsync(lab.Actor, trade, token);
        int sellerPid = await SeeOperationLock(lab, trade.OperationId, sale, token, blockedBy: blocker.ProcessID);
        // The sale already owns both inventory locks. The quest's outbox and receipt need
        // KEY SHARE on Alice. A stronger FOR UPDATE here would create the reverse wait.
        Assert.True(await lab.ReadAsync<bool>("""
            select true from game.players where world_id=@world and character_id=1 for key share nowait
            """));
        using var gate = new CommitGate(lab, token);
        var reward = Task.Run(() => gate.Store.CompleteQuestAsync(lab.Actor, quest, token), token);
        try
        {
            await gate.WaitForWriter(reward, token);
            int questPid = await SeeOperationLock(lab, quest.OperationId, reward, token);
            await transaction.CommitAsync(token);
            Assert.Equal(sellerPid, await SeeOperationLock(lab, trade.OperationId, sale, token, blockedBy: questPid));
        }
        finally { gate.Release(); }

        var results = await Task.WhenAll(reward, sale);
        Assert.Equal(quest.OperationId, results[0].OperationId);
        Assert.Equal(trade.OperationId, results[1].OperationId);
        Assert.Equal(quest.OperationId, await lab.ReadAsync<Guid>(
            "select operation_id from runtime.events where world_id=@world and stream_id='player/1' and version=1"));
        Assert.Equal(trade.OperationId, await lab.ReadAsync<Guid>(
            "select operation_id from runtime.events where world_id=@world and stream_id='player/1' and version=2"));
    }

    private static async Task AssertNoEffects(GameLab lab)
    {
        Assert.True(await lab.ReadAsync<bool>("""
            select not exists (select from operations.receipts where world_id=@world)
               and not exists (select from operations.outbox where world_id=@world)
               and not exists (select from runtime.events where world_id=@world)
               and not exists (select from runtime.streams where world_id=@world)
               and not exists (select from game.mail where world_id=@world)
               and not exists (select from economy.reward_claims where world_id=@world)
            """));
    }

    // A bigint advisory lock is represented by its two unsigned 32-bit halves and objsubid=1.
    // Correlate that exact world/operation with the actual blocking backend, including waits
    // on a row or transaction id.
    private static async Task<int> SeeOperationLock(GameLab lab, Guid operationId, Task pending,
        CancellationToken token, int blockedBy = 0, bool granted = true)
    {
        await using var observer = await lab.Source.OpenConnectionAsync(token);
        await using var query = new NpgsqlCommand("""
            with op as (select hashtextextended(@world::text || '/' || @id::text,0) as key)
            select l.pid from pg_locks l cross join op
            where l.locktype='advisory' and l.objsubid=1 and l.granted=@granted
              and l.database=(select oid from pg_database where datname=current_database())
              and l.classid::bigint=((op.key >> 32) & 4294967295)
              and l.objid::bigint=(op.key & 4294967295)
              and (@blocker=0 or @blocker=any(pg_blocking_pids(l.pid)))
            """, observer);
        query.Parameters.AddWithValue("world", lab.World);
        query.Parameters.AddWithValue("id", operationId);
        query.Parameters.AddWithValue("granted", granted);
        query.Parameters.AddWithValue("blocker", blockedBy);
        while (!pending.IsCompleted)
        {
            if (await query.ExecuteScalarAsync(token) is int pid) return pid;
            await Task.Yield();
        }
        await pending;
        throw new InvalidOperationException($"Operation {operationId} finished before its expected lock was observed.");
    }

    private sealed class CommitGate : IDisposable
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _resume = new();
        internal GameStore Store { get; }

        internal CommitGate(GameLab lab, CancellationToken token, bool rollback = false)
        {
            Store = new GameStore(lab.Source)
            {
                Probe = stage =>
                {
                    if (stage != WriteStage.BeforeCommit) return;
                    _entered.SetResult();
                    _resume.Wait(token);
                    if (rollback) throw new IOException("Simulated rollback at the commit gate.");
                }
            };
        }

        internal async Task WaitForWriter(Task writer, CancellationToken token)
        {
            var reached = await Task.WhenAny(_entered.Task, writer).WaitAsync(token);
            await reached;
            Assert.Same(_entered.Task, reached);
        }

        internal void Release() => _resume.Set();
        public void Dispose() => _resume.Dispose();
    }
}
