using Microsoft.EntityFrameworkCore;

namespace FourOpen.Game.Persistence;

public sealed partial class GameStore
{
    /// <summary>The run, eligibility and reward come from the authoritative progression row.
    /// This profile supports one grant per run. Picking up mail never deletes the claim.</summary>
    public Task<GameReceipt> CompleteQuestAsync(GameActor actor, QuestCommand quest, CancellationToken token = default) =>
        TransactionAsync(async db =>
        {
            var hash = Fingerprint(quest);
            var prior = await BeginAsync(db, actor, quest.OperationId, "quest", hash, token);
            if (prior != null) return prior;

            // Read the eligible reward only after acquiring its lock. An administrative
            // withdrawal committed while this request waits must be visible to this check.
            var run = await db.Quests.FromSqlInterpolated($"""
                SELECT * FROM game.quest_runs
                 WHERE world_id = {actor.WorldId} AND run_id = {quest.RunId} AND character_id = {actor.CharacterId}
                 FOR UPDATE
                """).SingleOrDefaultAsync(token);
            if (run is not { Eligible: true, Completed: false } ||
                run.Version != quest.ExpectedVersion || run.RewardIndex != quest.RewardIndex)
                throw new GameRuleException("Unknown, stale, ineligible or completed quest run.");

            run.Completed = true;
            run.Version = checked(run.Version + 1);
            try { await db.SaveChangesAsync(token); }
            catch (DbUpdateConcurrencyException) { throw new GameRuleException("Quest changed concurrently."); }
            Probe?.Invoke(WriteStage.AfterEfSave);

            var mail = Guid.NewGuid();
            var receipt = new GameReceipt(quest.OperationId, Guid.NewGuid(), mail);
            await using var claim = Sql(db, """
                INSERT INTO economy.reward_claims (world_id, run_id, reward_index, operation_id, mail_id)
                VALUES (@world, @run, @idx, @op, @mail)
                ON CONFLICT (world_id, run_id, reward_index) DO NOTHING
                """, ("world", actor.WorldId), ("run", run.RunId), ("idx", run.RewardIndex),
                ("op", quest.OperationId), ("mail", mail));
            if (await claim.ExecuteNonQueryAsync(token) != 1)
                throw new GameRuleException("The reward was already issued.");

            await using var send = Sql(db, """
                INSERT INTO game.mail (world_id, mail_id, receiver_id, run_id, reward_index, reward_id, quantity)
                VALUES (@world, @mail, @actor, @run, @idx, @reward, @quantity)
                """, ("world", actor.WorldId), ("mail", mail), ("actor", actor.CharacterId),
                ("run", run.RunId), ("idx", run.RewardIndex), ("reward", run.RewardId), ("quantity", run.Quantity));
            await send.ExecuteNonQueryAsync(token);
            await RecordEffectAsync(db, actor, quest.OperationId, actor.CharacterId, 0, new
            {
                Type = "quest.completed", run.RunId, run.QuestId, run.Version, run.RewardIndex, run.RewardId,
                run.Quantity, MailId = mail
            }, token);
            await QueueMessageAsync(db, actor.WorldId, receipt, actor.CharacterId, token);
            await SaveReceiptAsync(db, actor, "quest", hash, receipt, token);
            return receipt;
        }, token);
}
