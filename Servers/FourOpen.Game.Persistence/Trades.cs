namespace FourOpen.Game.Persistence;

public sealed partial class GameStore
{
    private sealed record PlayerInventory(long Id, long Coins, long Version, int Capacity);

    /// <summary>Commit one pre-agreed exchange inside the local authority. The caller cannot
    /// alter either participant's consent, the agreed price or the server's item version.</summary>
    public Task<GameReceipt> CommitTradeAsync(GameActor actor, TradeCommand trade, CancellationToken token = default) =>
        TransactionAsync(async db =>
        {
            var hash = Fingerprint(trade);
            var prior = await BeginAsync(db, actor, trade.OperationId, "trade", hash, token);
            if (prior != null) return prior;

            var world = actor.WorldId;
            var parties = new Dictionary<long, PlayerInventory>(2);
            // Lock in key order even when the roles in a concurrent exchange are reversed.
            // Keys do not change. Allow foreign-key checks of concurrent quest receipts.
            await using (var players = Sql(db, """
                SELECT character_id, coins, inventory_version, capacity
                  FROM game.players WHERE world_id = @world AND region = @region
                   AND character_id IN (@seller, @buyer) ORDER BY character_id FOR NO KEY UPDATE
                """, ("world", world), ("region", actor.Region), ("seller", actor.CharacterId), ("buyer", trade.BuyerId)))
            await using (var rows = await players.ExecuteReaderAsync(token))
            {
                while (await rows.ReadAsync(token))
                    parties.Add(rows.GetInt64(0), new(rows.GetInt64(0), rows.GetInt64(1), rows.GetInt64(2), rows.GetInt32(3)));
            }

            if (parties.Count != 2 || !parties.TryGetValue(actor.CharacterId, out var seller) ||
                !parties.TryGetValue(trade.BuyerId, out var buyer) || seller.Version != trade.SellerVersion ||
                buyer.Version != trade.BuyerVersion || trade.TargetSlot < 0 || trade.TargetSlot >= buyer.Capacity ||
                trade.Price <= 0 || buyer.Coins < trade.Price || seller.Coins > long.MaxValue - trade.Price)
                throw new GameRuleException("Trade participants, versions, capacity or funds do not match.");

            await using var agreement = Sql(db, """
                UPDATE economy.trade_agreements SET consumed = true
                 WHERE world_id = @world AND agreement_id = @agreement AND NOT consumed
                   AND seller_approved AND buyer_approved AND seller_id = @seller AND buyer_id = @buyer
                   AND seller_version = @sv AND buyer_version = @bv
                   AND item_id = @item AND target_slot = @slot AND price = @price
                 RETURNING item_version
                """, ("world", world), ("agreement", trade.AgreementId), ("seller", seller.Id), ("buyer", buyer.Id),
                ("sv", seller.Version), ("bv", buyer.Version), ("item", trade.ItemId), ("slot", trade.TargetSlot), ("price", trade.Price));
            if (await agreement.ExecuteScalarAsync(token) is not long itemVersion)
                throw new GameRuleException("Missing, changed or consumed agreement.");

            await using var item = Sql(db, """
                UPDATE economy.items SET owner_id = @buyer, slot = @slot, version = version + 1
                 WHERE world_id = @world AND item_id = @item AND owner_id = @seller AND version = @version
                   AND NOT EXISTS (SELECT 1 FROM economy.items WHERE world_id = @world AND owner_id = @buyer AND slot = @slot)
                """, ("world", world), ("seller", seller.Id), ("buyer", buyer.Id),
                ("slot", trade.TargetSlot), ("item", trade.ItemId), ("version", itemVersion));
            if (await item.ExecuteNonQueryAsync(token) != 1)
                throw new GameRuleException("Item changed or target slot occupied.");

            long sellerCoins = seller.Coins + trade.Price, buyerCoins = buyer.Coins - trade.Price;
            await using var balances = Sql(db, """
                UPDATE game.players SET inventory_version = inventory_version + 1,
                    coins = CASE WHEN character_id = @seller THEN @credit ELSE @debit END
                 WHERE world_id = @world AND character_id IN (@seller, @buyer)
                """, ("world", world), ("seller", seller.Id), ("buyer", buyer.Id),
                ("credit", sellerCoins), ("debit", buyerCoins));
            if (await balances.ExecuteNonQueryAsync(token) != 2)
                throw new GameRuleException("Trade participants changed.");

            var receipt = new GameReceipt(trade.OperationId, Guid.NewGuid(), SellerCoins: sellerCoins, BuyerCoins: buyerCoins);
            var effect = new
            {
                Type = "trade.committed", trade.AgreementId, SellerId = seller.Id, BuyerId = buyer.Id,
                trade.ItemId, trade.TargetSlot, trade.Price, SellerCoins = sellerCoins, BuyerCoins = buyerCoins,
                SellerVersion = seller.Version + 1, BuyerVersion = buyer.Version + 1, ItemVersion = itemVersion + 1
            };
            await RecordEffectAsync(db, actor, receipt.OperationId, seller.Id, 0, effect, token);
            await RecordEffectAsync(db, actor, receipt.OperationId, buyer.Id, 1, effect, token);
            await QueueMessageAsync(db, world, receipt, buyer.Id, token);
            await SaveReceiptAsync(db, actor, "trade", hash, receipt, token);
            return receipt;
        }, token);
}
