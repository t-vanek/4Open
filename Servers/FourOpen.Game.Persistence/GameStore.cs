using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace FourOpen.Game.Persistence;

/// <summary>Verified server-side caller context. Never construct this from an untrusted game packet.</summary>
public sealed record GameActor(Guid WorldId, long CharacterId, string Region, long Generation, string Owner);
public sealed record TradeCommand(Guid OperationId, Guid AgreementId, long BuyerId, long ItemId,
    int TargetSlot, long Price, long SellerVersion, long BuyerVersion);
public sealed record QuestCommand(Guid OperationId, Guid RunId, int RewardIndex, long ExpectedVersion);
public sealed record GameReceipt(Guid OperationId, Guid MessageId, Guid? MailId = null, long? SellerCoins = null,
    long? BuyerCoins = null, long? StreamVersion = null);

public sealed class GameRuleException(string reason) : Exception(reason);
internal enum WriteStage { AfterEfSave, BeforeCommit, AfterCommit, AfterDelivery }

/// <summary>One long-lived data source owned by the host. A fresh context and one transaction
/// per attempt. An uncertain commit is resolved by the original id, never a new command.</summary>
public sealed partial class GameStore(NpgsqlDataSource dataSource)
{
    internal Action<WriteStage>? Probe { get; init; }

    private async Task<T> TransactionAsync<T>(Func<GameDbContext, Task<T>> run, CancellationToken token)
    {
        await using var db = new GameDbContext(dataSource);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        var result = await run(db);
        Probe?.Invoke(WriteStage.BeforeCommit);
        if (db.CheckedActor is { } actor) await RequireAuthorityAsync(db, actor, token);
        await tx.CommitAsync(token);
        Probe?.Invoke(WriteStage.AfterCommit);
        return result;
    }

    private static NpgsqlCommand Sql(GameDbContext db, string sql, params (string Name, object Value)[] parameters)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var tx = (NpgsqlTransaction?)db.Database.CurrentTransaction?.GetDbTransaction()
            ?? throw new InvalidOperationException("The game store requires an explicit transaction.");
        var command = new NpgsqlCommand(sql, connection, tx);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static async Task RequireAuthorityAsync(GameDbContext db, GameActor actor, CancellationToken token)
    {
        // The handover writer needs an exclusive lock on this same row. The second check
        // uses database wall time after waiting on inventory, quest and stream locks.
        await using var check = Sql(db, """
            SELECT 1 FROM runtime.authority a
              JOIN game.players p USING (world_id, region)
             WHERE a.world_id = @world AND a.region = @region AND a.owner_id = @owner
               AND a.generation = @generation AND a.active AND a.valid_until > clock_timestamp()
               AND p.character_id = @actor
             FOR SHARE OF a
            """, ("world", actor.WorldId), ("actor", actor.CharacterId), ("region", actor.Region),
            ("owner", actor.Owner), ("generation", actor.Generation));
        if (await check.ExecuteScalarAsync(token) == null)
            throw new GameRuleException("Inactive authority, stale generation or unknown player.");
        db.CheckedActor = actor;
    }

    public Task<GameReceipt?> GetOperationAsync(GameActor actor, Guid operationId, CancellationToken token = default) =>
        TransactionAsync(async db =>
        {
            await ReserveOperationAsync(db, actor.WorldId, operationId, token);
            await RequireAuthorityAsync(db, actor, token);
            return await FindReceiptAsync(db, actor, operationId, null, null, token);
        }, token);

    private static async Task<GameReceipt?> BeginAsync(GameDbContext db, GameActor actor, Guid operationId,
        string kind, byte[] fingerprint, CancellationToken token)
    {
        await ReserveOperationAsync(db, actor.WorldId, operationId, token);
        await RequireAuthorityAsync(db, actor, token);
        return await FindReceiptAsync(db, actor, operationId, kind, fingerprint, token);
    }

    private static async Task ReserveOperationAsync(GameDbContext db, Guid world, Guid operationId, CancellationToken token)
    {
        if (operationId == Guid.Empty) throw new GameRuleException("A stable operation id is required.");
        // Serialize equal ids across connections, even before a receipt exists. A 64-bit hash
        // collision can only serialize unrelated requests: lookup still uses the full pair.
        await using var reserve = Sql(db, """
            SELECT pg_advisory_xact_lock(hashtextextended(@world::text || '/' || @id::text, 0))
            """, ("world", world), ("id", operationId));
        await reserve.ExecuteNonQueryAsync(token);
    }

    private static async Task<GameReceipt?> FindReceiptAsync(GameDbContext db, GameActor actor, Guid id,
        string? kind, byte[]? fingerprint, CancellationToken token)
    {
        await using var command = Sql(db, """
            SELECT actor_id, kind, fingerprint, message_id, mail_id, seller_coins, buyer_coins, stream_version
            FROM operations.receipts WHERE world_id = @world AND operation_id = @id
            """, ("world", actor.WorldId), ("id", id));
        await using var row = await command.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token)) return null;
        if (row.GetInt64(0) != actor.CharacterId || kind != null &&
            (row.GetString(1) != kind || !CryptographicOperations.FixedTimeEquals(row.GetFieldValue<byte[]>(2), fingerprint!)))
            throw new GameRuleException("Operation id belongs to a different caller or command.");
        return new GameReceipt(id, row.IsDBNull(3) ? Guid.Empty : row.GetGuid(3),
            row.IsDBNull(4) ? null : row.GetGuid(4), row.IsDBNull(5) ? null : row.GetInt64(5),
            row.IsDBNull(6) ? null : row.GetInt64(6), row.IsDBNull(7) ? null : row.GetInt64(7));
    }

    private static async Task SaveReceiptAsync(GameDbContext db, GameActor actor, string kind, byte[] fingerprint,
        GameReceipt receipt, CancellationToken token)
    {
        await using var command = Sql(db, """
            INSERT INTO operations.receipts
                (world_id, operation_id, actor_id, kind, fingerprint, message_id, mail_id, seller_coins, buyer_coins, stream_version)
            VALUES (@world, @id, @actor, @kind, @hash, @message, @mail, @seller, @buyer, @version)
            """, ("world", actor.WorldId), ("id", receipt.OperationId), ("actor", actor.CharacterId),
            ("kind", kind), ("hash", fingerprint),
            ("message", receipt.MessageId == Guid.Empty ? DBNull.Value : receipt.MessageId),
            ("mail", (object?)receipt.MailId ?? DBNull.Value), ("seller", (object?)receipt.SellerCoins ?? DBNull.Value),
            ("buyer", (object?)receipt.BuyerCoins ?? DBNull.Value), ("version", (object?)receipt.StreamVersion ?? DBNull.Value));
        await command.ExecuteNonQueryAsync(token);
    }

    private static byte[] Fingerprint<T>(T command) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(command));
}
