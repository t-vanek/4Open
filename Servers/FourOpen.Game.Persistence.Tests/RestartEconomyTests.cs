using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace FourOpen.Game.Persistence.Tests;

/// <summary>S5 across two test processes and a PostgreSQL restart. Each case owns a separate
/// world. Reopen creates new fixture IDs, so retries use the original commands from the proof.</summary>
public sealed class RestartEconomyTests
{
    private sealed record Proof<T>(Guid World, DateTime StartedAt, T Input);
    private sealed record Sale(TradeCommand Command, byte[] Before);
    private sealed record Reward(QuestCommand Command, Guid NextRun, Guid? LosingAttempt);

    private static async Task AcrossRestart<T>(string name, Func<GameLab, Task<T>> write, Func<GameLab, T, Task> verify)
    {
        string path = Path.Combine(Environment.GetEnvironmentVariable("FOUROPEN_TEST_PROOF")!, $"economy-{name}.json");
        const string started = "SELECT pg_postmaster_start_time()";
        if (Environment.GetEnvironmentVariable("FOUROPEN_TEST_PHASE") == "restart")
        {
            var proof = JsonSerializer.Deserialize<Proof<T>>(await File.ReadAllBytesAsync(path))!;
            await using var reopened = GameLab.Reopen(proof.World);
            Assert.NotEqual(proof.StartedAt, await reopened.ReadAsync<DateTime>(started));
            await verify(reopened, proof.Input);
            return;
        }

        await using var lab = await GameLab.CreateAsync();
        var input = new Proof<T>(lab.World, await lab.ReadAsync<DateTime>(started), await write(lab));
        await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(input));
    }

    [PostgresTheory]
    [InlineData("lost-reply")]
    [InlineData("before-commit")]
    [InlineData("seller-version")]
    [InlineData("buyer-version")]
    [InlineData("occupied-slot")]
    [InlineData("funds")]
    public Task T842RetainsBothInventoriesAndTheOriginalTerms(string scenario) =>
        AcrossRestart<Sale>($"T842-{scenario}", async lab =>
        {
            var command = new TradeCommand(Guid.NewGuid(), lab.Agreement, 2, 417, 2, 30, 1, 1);
            string? change = scenario switch
            {
                "seller-version" => "UPDATE game.players SET inventory_version=2 WHERE world_id=@world AND character_id=1",
                "buyer-version" => "UPDATE game.players SET inventory_version=2 WHERE world_id=@world AND character_id=2",
                "occupied-slot" => "INSERT INTO economy.items(world_id,item_id,owner_id,slot) VALUES (@world,418,2,2)",
                "funds" => "UPDATE game.players SET coins=29 WHERE world_id=@world AND character_id=2",
                _ => null
            };
            if (change != null) await lab.ExecuteAsync(change);
            var before = await TradeDigest(lab);
            if (change != null)
                await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.CommitTradeAsync(lab.Actor, command));
            else
            {
                var failure = scenario == "lost-reply" ? WriteStage.AfterCommit : WriteStage.BeforeCommit;
                await Assert.ThrowsAsync<IOException>(() => lab.Failing(failure).CommitTradeAsync(lab.Actor, command));
            }
            return new Sale(command, before);
        }, async (lab, sale) =>
        {
            var command = sale.Command;
            var saved = await lab.Store.GetOperationAsync(lab.Actor, command.OperationId);
            if (scenario != "lost-reply")
            {
                Assert.Null(saved);
                Assert.Equal(sale.Before, await TradeDigest(lab));
                await AssertRows(lab, 0, 0, 0);
                if (scenario != "before-commit")
                {
                    await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.CommitTradeAsync(lab.Actor, command));
                    Assert.Equal(sale.Before, await TradeDigest(lab));
                    await AssertRows(lab, 0, 0, 0);
                    return;
                }
                saved = await lab.Store.CommitTradeAsync(lab.Actor, command);
            }

            Assert.NotNull(saved);
            Assert.Equal(130L, saved.SellerCoins);
            Assert.Equal(170L, saved.BuyerCoins);
            Assert.True(await lab.ReadAsync<bool>("""
                SELECT (SELECT count(*)=2 AND sum(coins)=300 AND bool_and(inventory_version=2 AND
                            coins=CASE character_id WHEN 1 THEN 130 WHEN 2 THEN 170 END)
                        FROM game.players WHERE world_id=@world)
                   AND (SELECT count(*)=1 AND bool_and(item_id=417 AND owner_id=2 AND slot=2 AND quantity=1 AND version=2)
                        FROM economy.items WHERE world_id=@world)
                   AND (SELECT consumed FROM economy.trade_agreements WHERE world_id=@world)
                """));
            var committed = await TradeDigest(lab);
            Assert.Equal(saved, await lab.Store.CommitTradeAsync(lab.Actor, command));
            await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.CommitTradeAsync(lab.Actor, command with { Price = 40 }));
            Assert.Equal(committed, await TradeDigest(lab));
            Assert.Equal(saved, await lab.Store.GetOperationAsync(lab.Actor, command.OperationId));
            await AssertRows(lab, 1, 2, 0);
        });

    private static async Task<byte[]> TradeDigest(GameLab lab) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(await lab.ReadAsync<string>("""
            SELECT jsonb_build_array(
                (SELECT jsonb_agg(p ORDER BY character_id) FROM game.players p WHERE world_id=@world),
                (SELECT jsonb_agg(i ORDER BY item_id) FROM economy.items i WHERE world_id=@world),
                (SELECT to_jsonb(a) FROM economy.trade_agreements a WHERE world_id=@world))::text
            """)));

    [PostgresTheory]
    [InlineData("after-ef")]
    [InlineData("before-commit")]
    [InlineData("concurrent-lost-reply")]
    public Task Q17RestoresAnOpenRunOrOneDurableClaim(string scenario) =>
        AcrossRestart<Reward>($"Q17-{scenario}", async lab =>
        {
            var command = new QuestCommand(Guid.NewGuid(), lab.Run, 0, 1);
            if (scenario != "concurrent-lost-reply")
            {
                var failure = scenario == "after-ef" ? WriteStage.AfterEfSave : WriteStage.BeforeCommit;
                await Assert.ThrowsAsync<IOException>(() => lab.Failing(failure).CompleteQuestAsync(lab.Actor, command));
                return new Reward(command, lab.OtherRun, null);
            }

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<QuestCommand?> Attempt(QuestCommand request)
            {
                await start.Task;
                var error = await Record.ExceptionAsync(() =>
                    lab.Failing(WriteStage.AfterCommit).CompleteQuestAsync(lab.Actor, request));
                if (error is GameRuleException) return null;
                Assert.IsType<IOException>(error);
                return request;
            }
            var rival = command with { OperationId = Guid.NewGuid() };
            var both = Task.WhenAll(Attempt(command), Attempt(rival));
            start.SetResult();
            var winner = Assert.Single((await both.WaitAsync(TimeSpan.FromSeconds(30))).OfType<QuestCommand>());
            await lab.ExecuteAsync("UPDATE game.mail SET claimed=true WHERE world_id=@world AND run_id=@run");
            return new Reward(winner, lab.OtherRun, winner == command ? rival.OperationId : command.OperationId);
        }, async (lab, reward) =>
        {
            var command = reward.Command;
            var saved = await lab.Store.GetOperationAsync(lab.Actor, command.OperationId);
            if (reward.LosingAttempt is not { } loser)
            {
                Assert.Null(saved);
                Assert.True(await lab.ReadAsync<bool>("""
                    SELECT count(*)=2 AND bool_and(NOT completed AND version=1)
                    FROM game.quest_runs WHERE world_id=@world
                    """));
                await AssertRows(lab, 0, 0, 0);
                var retried = await lab.Store.CompleteQuestAsync(lab.Actor, command);
                Assert.Equal(retried.MailId, await lab.ReadAsync<Guid>("SELECT mail_id FROM game.mail WHERE world_id=@world"));
                await AssertRows(lab, 1, 1, 1);
                return;
            }

            Assert.NotNull(saved);
            Assert.Null(await lab.Store.GetOperationAsync(lab.Actor, loser));
            await AssertRows(lab, 1, 1, 1);
            Assert.Equal(saved.MailId, await lab.ReadAsync<Guid>("""
                SELECT mail_id FROM game.mail WHERE world_id=@world AND claimed AND receiver_id=1 AND reward_id=901 AND quantity=3
                """));
            Assert.Equal(saved, await lab.Store.CompleteQuestAsync(lab.Actor, command));
            var duplicate = command with { OperationId = Guid.NewGuid(), ExpectedVersion = 2 };
            await Assert.ThrowsAsync<GameRuleException>(() => lab.Store.CompleteQuestAsync(lab.Actor, duplicate));
            Assert.Null(await lab.Store.GetOperationAsync(lab.Actor, duplicate.OperationId));
            await AssertRows(lab, 1, 1, 1);

            var next = command with { OperationId = Guid.NewGuid(), RunId = reward.NextRun };
            var second = await lab.Store.CompleteQuestAsync(lab.Actor, next);
            Assert.NotEqual(saved.MailId, second.MailId);
            Assert.Equal(reward.NextRun, await lab.ReadAsync<Guid>("SELECT run_id FROM game.mail WHERE world_id=@world AND NOT claimed"));
            Assert.Equal(command.RunId, await lab.ReadAsync<Guid>("SELECT run_id FROM game.mail WHERE world_id=@world AND claimed"));
            await AssertRows(lab, 2, 2, 2);
        });

    private static async Task AssertRows(GameLab lab, long operations, long events, long rewards)
    {
        // The two observer entries per award must belong to one backend and transaction.
        Assert.Equal(new[] { operations, operations, events, rewards, rewards, rewards, 2 * rewards, rewards },
            await lab.ReadAsync<long[]>("""
                SELECT ARRAY[
                    (SELECT count(*) FROM operations.receipts WHERE world_id=@world),
                    (SELECT count(*) FROM operations.outbox WHERE world_id=@world),
                    (SELECT count(*) FROM runtime.events WHERE world_id=@world),
                    (SELECT count(*) FROM economy.reward_claims WHERE world_id=@world),
                    (SELECT count(*) FROM game.mail WHERE world_id=@world),
                    (SELECT count(*) FROM game.quest_runs WHERE world_id=@world AND completed AND version=2),
                    (SELECT count(*) FROM operations.lab_transactions WHERE world_id=@world),
                    (SELECT count(DISTINCT (pid,txid)) FROM operations.lab_transactions WHERE world_id=@world)]
                """));
    }
}
