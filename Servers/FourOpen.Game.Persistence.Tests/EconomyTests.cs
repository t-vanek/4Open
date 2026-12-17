using Npgsql;
using Xunit;

namespace FourOpen.Game.Persistence.Tests;

/// <summary>S5. T-842 and Q-17 use isolated fixture amounts and reward data.
/// SQL assertions read the committed state through an independent connection.</summary>
public sealed class EconomyTests
{
    private static TradeCommand Trade(GameLab lab) => new(Guid.NewGuid(), lab.Agreement, 2, 417, 2, 30, 1, 1);
    private static QuestCommand Quest(GameLab lab) => new(Guid.NewGuid(), lab.Run, 0, 1);

    [PostgresFact]
    public async Task T842LostReplyReturnsTheOriginalResultAndRejectsChangedTermsOrCommandType()
    {
        await using var lab = await GameLab.CreateAsync();
        var cmd = Trade(lab);
        var failing = lab.Failing(WriteStage.AfterCommit);
        await Assert.ThrowsAsync<IOException>(() => failing.CommitTradeAsync(lab.Actor, cmd));

        await using var reopened = GameLab.Reopen(lab.World);
        var saved = Assert.IsType<GameReceipt>(await reopened.Store.GetOperationAsync(lab.Actor, cmd.OperationId));
        Assert.Equal(cmd.OperationId, saved.OperationId);
        await AssertTrade(lab, saved);
        Assert.Equal(saved, await reopened.Store.CommitTradeAsync(lab.Actor, cmd));
        await Assert.ThrowsAsync<GameRuleException>(() =>
            lab.Store.CommitTradeAsync(lab.Actor, cmd with { Price = 40 }));
        await Assert.ThrowsAsync<GameRuleException>(() =>
            lab.Store.CompleteQuestAsync(lab.Actor, Quest(lab) with { OperationId = cmd.OperationId }));
        await AssertTrade(lab, saved);
        await AssertQuestOpen(lab);
    }

    [PostgresFact]
    public async Task T842AnUnusedOperationIdDoesNotAuthorizeChangesToTheAgreedTerms()
    {
        await using var lab = await GameLab.CreateAsync();
        var cmd = Trade(lab);
        string before = await TradeSnapshot(lab);
        await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.CommitTradeAsync(lab.Actor, cmd with { Price = 40 }));
        await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.CommitTradeAsync(lab.Actor, cmd with { TargetSlot = 1 }));
        Assert.Equal(before, await TradeSnapshot(lab));
        await AssertNoReceiptOrEvents(lab, cmd.OperationId);
        await AssertTrade(lab, await lab.Store.CommitTradeAsync(lab.Actor, cmd));
    }

    [PostgresFact]
    public async Task T842FailureBeforeCommitRollsBackBothInventoriesAndAllowsTheSameIdToRetry()
    {
        await using var lab = await GameLab.CreateAsync();
        var cmd = Trade(lab);
        string before = await TradeSnapshot(lab);
        await Assert.ThrowsAsync<IOException>(() =>
            lab.Failing(WriteStage.BeforeCommit).CommitTradeAsync(lab.Actor, cmd));
        Assert.Equal(before, await TradeSnapshot(lab));
        await AssertNoReceiptOrEvents(lab, cmd.OperationId);
        await AssertTrade(lab, await lab.Store.CommitTradeAsync(lab.Actor, cmd));
    }

    [PostgresTheory]
    [InlineData("seller version")]
    [InlineData("buyer version")]
    [InlineData("item version")]
    [InlineData("seller consent")]
    [InlineData("buyer consent")]
    [InlineData("occupied slot")]
    [InlineData("capacity")]
    [InlineData("funds")]
    public async Task T842RejectsAChangedPreconditionWithoutTouchingEitherParticipant(string change)
    {
        await using var lab = await GameLab.CreateAsync();
        var cmd = Trade(lab);
        await lab.ExecuteAsync(change switch
        {
            "seller version" => "update game.players set inventory_version=2 where world_id=@world and character_id=1",
            "buyer version" => "update game.players set inventory_version=2 where world_id=@world and character_id=2",
            "item version" => "update economy.items set version=2 where world_id=@world and item_id=417",
            "seller consent" => "update economy.trade_agreements set seller_approved=false where world_id=@world and agreement_id=@agreement",
            "buyer consent" => "update economy.trade_agreements set buyer_approved=false where world_id=@world and agreement_id=@agreement",
            "occupied slot" => "insert into economy.items(world_id,item_id,owner_id,slot) values (@world,418,2,2)",
            "capacity" => "update game.players set capacity=1 where world_id=@world and character_id=2",
            "funds" => "update game.players set coins=29 where world_id=@world and character_id=2",
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        });
        string before = await TradeSnapshot(lab);
        await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.CommitTradeAsync(lab.Actor, cmd));
        Assert.Equal(before, await TradeSnapshot(lab));
        await AssertNoReceiptOrEvents(lab, cmd.OperationId);
    }

    [PostgresTheory]
    [InlineData("version")]
    [InlineData("reward index")]
    [InlineData("eligibility")]
    [InlineData("owner")]
    public async Task Q17RejectsRequestsOutsideTheApprovedRun(string change)
    {
        await using var lab = await GameLab.CreateAsync();
        var cmd = Quest(lab);
        var actor = lab.Actor;
        switch (change)
        {
            case "version": cmd = cmd with { ExpectedVersion = 2 }; break;
            case "reward index": cmd = cmd with { RewardIndex = 1 }; break;
            case "owner": actor = actor with { CharacterId = 2 }; break;
            case "eligibility":
                await lab.ExecuteAsync("update game.quest_runs set eligible=false where world_id=@world and run_id=@run");
                break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.CompleteQuestAsync(actor, cmd));
        await AssertQuestOpen(lab);
        await AssertNoReceiptOrEvents(lab, cmd.OperationId);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Q17FailureAfterEfOrAfterMailLeavesAnOpenRunAndNoReward(bool afterEf)
    {
        await using var lab = await GameLab.CreateAsync();
        var cmd = Quest(lab);
        var failing = lab.Failing(afterEf ? WriteStage.AfterEfSave : WriteStage.BeforeCommit);
        await Assert.ThrowsAsync<IOException>(() => failing.CompleteQuestAsync(lab.Actor, cmd));
        await AssertQuestOpen(lab);
        await AssertNoReceiptOrEvents(lab, cmd.OperationId);
        Assert.Equal(0L, await lab.ReadAsync<long>("select count(*) from operations.lab_transactions where world_id=@world"));

        await AssertQuest(lab, await lab.Store.CompleteQuestAsync(lab.Actor, cmd));
    }

    [PostgresFact]
    public async Task Q17LostReplyAndClaimedMailCannotMintAnotherRewardButANewRunCan()
    {
        await using var lab = await GameLab.CreateAsync();
        var cmd = Quest(lab);
        await Assert.ThrowsAsync<IOException>(() =>
            lab.Failing(WriteStage.AfterCommit).CompleteQuestAsync(lab.Actor, cmd));
        await using var reopened = GameLab.Reopen(lab.World);
        var saved = Assert.IsType<GameReceipt>(await reopened.Store.GetOperationAsync(lab.Actor, cmd.OperationId));
        await AssertQuest(lab, saved);
        Assert.Equal(saved, await reopened.Store.CompleteQuestAsync(lab.Actor, cmd));
        await lab.ExecuteAsync("update game.mail set claimed=true where world_id=@world and run_id=@run");

        var duplicate = Quest(lab);
        await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.CompleteQuestAsync(lab.Actor, duplicate));
        Assert.Null(await lab.Store.GetOperationAsync(lab.Actor, duplicate.OperationId));
        Assert.Equal(saved, await lab.Store.CompleteQuestAsync(lab.Actor, cmd));
        Assert.True(await lab.ReadAsync<bool>("select claimed from game.mail where world_id=@world and run_id=@run"));
        await AssertSingleOperation(lab, saved, trade: false);
        await AssertRewardCounts(lab, 1);

        var next = Quest(lab) with { RunId = lab.OtherRun };
        var second = await lab.Store.CompleteQuestAsync(lab.Actor, next);
        Assert.Equal(next.OperationId, second.OperationId);
        Assert.NotEqual(saved.MessageId, second.MessageId);
        Assert.NotEqual(saved.MailId, second.MailId);
        Assert.Equal(second.MailId, await lab.ReadAsync<Guid>(
            "select mail_id from game.mail where world_id=@world and run_id=@other and not claimed"));
        Assert.Equal(second, await lab.Store.GetOperationAsync(lab.Actor, next.OperationId));
        await AssertRewardCounts(lab, 2);
        Assert.Equal(2L, await lab.ReadAsync<long>("select count(*) from operations.receipts where world_id=@world"));
        Assert.Equal(2L, await lab.ReadAsync<long>("select count(*) from operations.outbox where world_id=@world"));
        Assert.True(await lab.ReadAsync<bool>("""
            select count(*)=2 and count(distinct stream_id)=1 and max(version)-min(version)=1
            from runtime.events where world_id=@world
            """));
    }

    [PostgresTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ConcurrentRequestsHaveOneEffectAndOnlyAnExactRetrySharesTheReceipt(bool trade, bool sameId)
    {
        await using var lab = await GameLab.CreateAsync();
        Guid first = Guid.NewGuid(), second = sameId ? first : Guid.NewGuid();
        async Task<GameReceipt?> Attempt(Guid id)
        {
            try
            {
                return trade
                    ? await lab.Store.CommitTradeAsync(lab.Actor, Trade(lab) with { OperationId = id })
                    : await lab.Store.CompleteQuestAsync(lab.Actor, Quest(lab) with { OperationId = id });
            }
            catch (GameRuleException) when (!sameId) { return null; }
        }

        var results = await Race(() => Attempt(first), () => Attempt(second));
        GameReceipt winner;
        if (sameId)
        {
            winner = Assert.IsType<GameReceipt>(results[0]);
            Assert.Equal(first, winner.OperationId);
            Assert.Equal(winner, results[1]);
        }
        else
        {
            winner = Assert.Single(results.OfType<GameReceipt>());
            Assert.Equal(results[0] == null ? second : first, winner.OperationId);
            Assert.Null(await lab.Store.GetOperationAsync(lab.Actor, winner.OperationId == first ? second : first));
        }
        if (trade) await AssertTrade(lab, winner);
        else await AssertQuest(lab, winner);
    }

    [PostgresFact]
    public async Task ConcurrentT842AndQ17ShareTheFirstTwoVersionsOfAlicesStream()
    {
        await using var lab = await GameLab.CreateAsync();
        var trade = Trade(lab);
        var quest = Quest(lab);
        var results = await Race(() => lab.Store.CommitTradeAsync(lab.Actor, trade),
            () => lab.Store.CompleteQuestAsync(lab.Actor, quest));
        var sold = results[0];
        var rewarded = results[1];
        Assert.Equal(trade.OperationId, sold.OperationId);
        Assert.Equal(quest.OperationId, rewarded.OperationId);
        Assert.NotEqual(sold.MessageId, rewarded.MessageId);
        Assert.Equal(sold, await lab.Store.GetOperationAsync(lab.Actor, trade.OperationId));
        Assert.Equal(rewarded, await lab.Store.GetOperationAsync(lab.Actor, quest.OperationId));
        await AssertTradeBalancesAndItem(lab, sold);
        await AssertRewardCounts(lab, 1);
        Assert.Equal(rewarded.MailId, await lab.ReadAsync<Guid>(
            "select mail_id from game.mail where world_id=@world and run_id=@run"));

        // Either command may win the stream lock. Both results must be present in consecutive slots.
        Assert.Equal(2L, await lab.ReadAsync<long>(
            "select version from runtime.streams where world_id=@world and stream_id='player/1'"));
        Assert.True(await lab.ReadAsync<bool>("""
            select count(*)=2 and min(e.version)=1 and max(e.version)=2 and count(distinct e.operation_id)=2
                and count(*) filter (where r.kind='trade' and o.recipient_id=2)=1
                and count(*) filter (where r.kind='quest' and o.recipient_id=1)=1
            from runtime.events e
            join operations.receipts r using (world_id,operation_id)
            join operations.outbox o using (world_id,operation_id,message_id)
            where e.world_id=@world and e.stream_id='player/1' and r.actor_id=1
            """));
        Assert.Equal(sold.OperationId, await lab.ReadAsync<Guid>(
            "select operation_id from runtime.events where world_id=@world and stream_id='player/2' and version=1"));
        Assert.Equal(3L, await lab.ReadAsync<long>("select count(*) from runtime.events where world_id=@world"));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForeignKeysPreventRedirectingAlicesMailOrInboxToAnExistingPlayer(bool mail)
    {
        await using var lab = await GameLab.CreateAsync();
        var receipt = await lab.Store.CompleteQuestAsync(lab.Actor, Quest(lab));
        var error = await Assert.ThrowsAsync<PostgresException>(() => lab.ExecuteAsync(mail
            ? "update game.mail set receiver_id=2 where world_id=@world and run_id=@run"
            : """
              insert into operations.inbox (world_id,recipient_id,message_id)
              select world_id,2,message_id from operations.outbox where world_id=@world and recipient_id=1
              """));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
        Assert.Equal(mail ? "mail" : "inbox", error.TableName);
        await AssertQuest(lab, receipt);
        Assert.Equal(0L, await lab.ReadAsync<long>("select count(*) from operations.inbox where world_id=@world"));
        Assert.True(await lab.Store.DeliverAsync(lab.World, receipt.MessageId));
        Assert.Equal(1L, await lab.ReadAsync<long>("select character_id from game.notifications where world_id=@world"));
    }

    [PostgresFact]
    public async Task AnotherGenerationCannotStartAnOperationOrReadAndReplayAnExistingReceipt()
    {
        await using var lab = await GameLab.CreateAsync();
        var actor = lab.Actor;
        var wrongGeneration = actor with { Generation = actor.Generation + 1 };
        var trade = Trade(lab);
        var quest = Quest(lab);
        await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.CommitTradeAsync(wrongGeneration, trade));
        await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.CompleteQuestAsync(wrongGeneration, quest));
        await AssertNoReceiptOrEvents(lab, trade.OperationId);
        await AssertQuestOpen(lab);
        var receipt = await lab.Store.CommitTradeAsync(actor, trade);
        await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.GetOperationAsync(wrongGeneration, trade.OperationId));
        await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.CommitTradeAsync(wrongGeneration, trade));
        await AssertTrade(lab, receipt);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondCharacterCannotReadOrReplayTheOriginalActorsReceipt(bool trade)
    {
        await using var lab = await GameLab.CreateAsync();
        var offer = Trade(lab);
        var reward = Quest(lab);
        Task<GameReceipt> Submit(GameActor actor) => trade
            ? lab.Store.CommitTradeAsync(actor, offer)
            : lab.Store.CompleteQuestAsync(actor, reward);

        var receipt = await Submit(lab.Actor);
        var bob = lab.Actor with { CharacterId = 2 };
        await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.GetOperationAsync(bob, receipt.OperationId));
        await Assert.ThrowsAsync<GameRuleException>(() => Submit(bob));
        Assert.Equal(receipt, await Submit(lab.Actor));
        if (trade) await AssertTrade(lab, receipt);
        else await AssertQuest(lab, receipt);
    }

    [PostgresFact]
    public async Task TheSameOperationIdCanRepresentIndependentCommandsInTwoWorlds()
    {
        await using var first = await GameLab.CreateAsync();
        await using var second = await GameLab.CreateAsync();
        Assert.NotEqual(first.World, second.World);
        var trade = Trade(first);
        var quest = Quest(second) with { OperationId = trade.OperationId };
        string otherInventories = await TradeSnapshot(second);

        var sold = await first.Store.CommitTradeAsync(first.Actor, trade);
        Assert.Null(await second.Store.GetOperationAsync(second.Actor, trade.OperationId));
        var rewarded = await second.Store.CompleteQuestAsync(second.Actor, quest);
        Assert.Equal(trade.OperationId, sold.OperationId);
        Assert.Equal(trade.OperationId, rewarded.OperationId);
        await AssertTrade(first, sold);
        await AssertQuestOpen(first);
        await AssertQuest(second, rewarded);
        Assert.Equal(otherInventories, await TradeSnapshot(second));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecipientCommitsOnceEvenIfDeliveryConfirmationIsLost(bool trade)
    {
        await using var lab = await GameLab.CreateAsync();
        var receipt = trade
            ? await lab.Store.CommitTradeAsync(lab.Actor, Trade(lab))
            : await lab.Store.CompleteQuestAsync(lab.Actor, Quest(lab));
        Assert.Equal(0L, await lab.ReadAsync<long>("select count(*) from game.notifications where world_id=@world"));
        await Assert.ThrowsAsync<IOException>(() =>
            lab.Failing(WriteStage.AfterDelivery).DeliverAsync(lab.World, receipt.MessageId));
        Assert.False(await lab.ReadAsync<bool>("select delivered from operations.outbox where world_id=@world"));
        await AssertReceivedOnce();

        var attempts = await Race(() => lab.Store.DeliverAsync(lab.World, receipt.MessageId),
            () => lab.Store.DeliverAsync(lab.World, receipt.MessageId));
        Assert.Single(attempts, acknowledged => acknowledged);
        Assert.False(await lab.Store.DeliverAsync(lab.World, receipt.MessageId));
        Assert.True(await lab.ReadAsync<bool>("select delivered from operations.outbox where world_id=@world"));
        await AssertReceivedOnce();

        async Task AssertReceivedOnce()
        {
            Assert.Equal(1L, await lab.ReadAsync<long>("select count(*) from operations.inbox where world_id=@world"));
            Assert.Equal(1L, await lab.ReadAsync<long>("select count(*) from game.notifications where world_id=@world"));
            Assert.Equal(receipt.MessageId, await lab.ReadAsync<Guid>("""
                select i.message_id from operations.inbox i
                join game.notifications n using (world_id, message_id)
                join operations.outbox o using (world_id, message_id)
                where i.world_id=@world and n.character_id=i.recipient_id and i.recipient_id=o.recipient_id
                """));
            Assert.Equal(trade ? 2L : 1L, await lab.ReadAsync<long>(
                "select character_id from game.notifications where world_id=@world"));
        }
    }

    private static async Task<T[]> Race<T>(Func<Task<T>> first, Func<Task<T>> second)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<T> Submit(Func<Task<T>> request)
        {
            await start.Task;
            return await request();
        }
        var both = Task.WhenAll(Submit(first), Submit(second));
        start.SetResult();
        return await both.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static Task<string> TradeSnapshot(GameLab lab) => lab.ReadAsync<string>("""
        select jsonb_build_array(
            (select jsonb_agg(p order by character_id) from game.players p where world_id=@world),
            (select jsonb_agg(i order by item_id) from economy.items i where world_id=@world),
            (select to_jsonb(a) from economy.trade_agreements a where world_id=@world and agreement_id=@agreement)
        )::text
        """);

    private static async Task AssertTrade(GameLab lab, GameReceipt receipt)
    {
        await AssertSingleOperation(lab, receipt, trade: true);
        await AssertTradeBalancesAndItem(lab, receipt);
    }

    private static async Task AssertTradeBalancesAndItem(GameLab lab, GameReceipt receipt)
    {
        Assert.Equal(130L, receipt.SellerCoins);
        Assert.Equal(170L, receipt.BuyerCoins);
        Assert.Equal(130L, await lab.ReadAsync<long>("select coins from game.players where world_id=@world and character_id=1"));
        Assert.Equal(170L, await lab.ReadAsync<long>("select coins from game.players where world_id=@world and character_id=2"));
        Assert.Equal(300L, await lab.ReadAsync<long>(
            "select sum(coins)::bigint from game.players where world_id=@world and character_id in (1,2)"));
        Assert.Equal(2L, await lab.ReadAsync<long>(
            "select count(*) from game.players where world_id=@world and character_id in (1,2) and inventory_version=2"));
        Assert.True(await lab.ReadAsync<bool>("""
            select count(*)=1 and bool_and(owner_id=2 and slot=2 and quantity=1 and version=2)
            from economy.items where world_id=@world and item_id=417
            """));
        Assert.True(await lab.ReadAsync<bool>(
            "select consumed from economy.trade_agreements where world_id=@world and agreement_id=@agreement"));
    }

    private static async Task AssertQuestOpen(GameLab lab)
    {
        Assert.True(await lab.ReadAsync<bool>(
            "select not completed and version=1 from game.quest_runs where world_id=@world and run_id=@run"));
        Assert.Equal(0L, await lab.ReadAsync<long>("select count(*) from game.mail where world_id=@world"));
        Assert.Equal(0L, await lab.ReadAsync<long>("select count(*) from economy.reward_claims where world_id=@world"));
    }

    private static async Task AssertQuest(GameLab lab, GameReceipt receipt)
    {
        await AssertSingleOperation(lab, receipt, trade: false);
        await AssertRewardCounts(lab, 1);
        Assert.Equal(receipt.MailId, await lab.ReadAsync<Guid>(
            "select mail_id from game.mail where world_id=@world and run_id=@run and not claimed"));
        Assert.Equal(receipt.OperationId, await lab.ReadAsync<Guid>(
            "select operation_id from economy.reward_claims where world_id=@world and run_id=@run"));
        // The lab triggers capture the backend and top-level transaction. A savepoint may
        // assign a different xmin to the row written by EF inside that same transaction.
        Assert.True(await lab.ReadAsync<bool>("""
            select count(*) filter (where relation='quest_runs')=1
                and count(*) filter (where relation='mail')=1 and count(distinct (pid,txid))=1
            from operations.lab_transactions where world_id=@world
            """));
    }

    private static async Task AssertRewardCounts(GameLab lab, long expected)
    {
        Assert.Equal(expected, await lab.ReadAsync<long>("select count(*) from game.mail where world_id=@world"));
        Assert.Equal(expected, await lab.ReadAsync<long>("select count(*) from economy.reward_claims where world_id=@world"));
        Assert.Equal(expected, await lab.ReadAsync<long>("""
            select count(*) from economy.reward_claims c
            join game.mail m using (world_id,run_id,reward_index,mail_id)
            join game.quest_runs q using (world_id,run_id)
            where c.world_id=@world and q.completed and q.version=2 and q.character_id=1 and c.reward_index=0
                and m.receiver_id=1 and m.reward_id=901 and m.quantity=3
            """));
    }

    private static async Task AssertNoReceiptOrEvents(GameLab lab, Guid id)
    {
        Assert.Null(await lab.Store.GetOperationAsync(lab.Actor, id));
        Assert.Equal(0L, await lab.ReadAsync<long>("select count(*) from operations.receipts where world_id=@world"));
        Assert.Equal(0L, await lab.ReadAsync<long>("select count(*) from operations.outbox where world_id=@world"));
        Assert.Equal(0L, await lab.ReadAsync<long>("select count(*) from runtime.events where world_id=@world"));
    }

    private static async Task AssertSingleOperation(GameLab lab, GameReceipt receipt, bool trade)
    {
        Assert.NotEqual(Guid.Empty, receipt.MessageId);
        Assert.Equal(receipt, await lab.Store.GetOperationAsync(lab.Actor, receipt.OperationId));
        Assert.Equal(1L, await lab.ReadAsync<long>("select count(*) from operations.receipts where world_id=@world"));
        Assert.Equal(receipt.OperationId, await lab.ReadAsync<Guid>(
            "select operation_id from operations.receipts where world_id=@world and actor_id=1"));
        Assert.Equal(1L, await lab.ReadAsync<long>("select count(*) from operations.outbox where world_id=@world"));
        Assert.Equal(receipt.MessageId, await lab.ReadAsync<Guid>("""
            select o.message_id from operations.outbox o join operations.receipts r using (world_id,operation_id,message_id)
            where o.world_id=@world and not o.delivered
            """));
        Assert.Equal(trade ? 2L : 1L, await lab.ReadAsync<long>(
            "select count(*) from runtime.events where world_id=@world"));
        Assert.Equal(trade ? 2L : 1L, await lab.ReadAsync<long>("""
            select count(distinct e.stream_id) from runtime.events e
            join operations.receipts r using (world_id,operation_id) where e.world_id=@world
            """));
    }
}
