using Npgsql;
using Xunit;

namespace FourOpen.Game.Persistence.Tests;

internal sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute() => Skip = GameLab.Skip;
}

internal sealed class PostgresTheoryAttribute : TheoryAttribute
{
    public PostgresTheoryAttribute() => Skip = GameLab.Skip;
}

internal sealed class GameLab : IAsyncDisposable
{
    private static string? Connection => Environment.GetEnvironmentVariable("FOUROPEN_TEST_POSTGRES");
    internal static string? Skip => string.IsNullOrEmpty(Connection) ? "Run scripts/GamePersistence/run.py for isolated PostgreSQL." : null;
    internal NpgsqlDataSource Source { get; }
    internal GameStore Store { get; }
    internal Guid World { get; }
    internal Guid Agreement { get; } = Guid.NewGuid();
    internal Guid Run { get; } = Guid.NewGuid();
    internal Guid OtherRun { get; } = Guid.NewGuid();
    internal GameActor Actor => new(World, 1, "local", 1, "host-1");

    private GameLab(Guid world)
    {
        var settings = new NpgsqlConnectionStringBuilder(Connection);
        if (settings.Database != "fouropen_lab" || settings.Username != "four_open_lab" ||
            settings.Host is not { } host || !(host == "127.0.0.1" || host.StartsWith('/')))
            throw new InvalidOperationException("The lab requires a local test database and its DML role.");
        World = world;
        Source = NpgsqlDataSource.Create(settings.ConnectionString);
        Store = new GameStore(Source);
    }

    internal static GameLab Reopen(Guid world) => new(world);

    internal static async Task<GameLab> CreateAsync(Guid? world = null)
    {
        var lab = new GameLab(world ?? Guid.NewGuid());
        try
        {
            await lab.ExecuteAsync("""
                INSERT INTO identity.worlds VALUES (@world);
                INSERT INTO runtime.authority (world_id, region, owner_id, generation, active, valid_until)
                VALUES (@world, 'local', 'host-1', 1, true, clock_timestamp() + interval '1 hour');
                INSERT INTO game.players (world_id, character_id, region, coins, inventory_version, capacity)
                VALUES (@world, 1, 'local', 100, 1, 8), (@world, 2, 'local', 200, 1, 8);
                INSERT INTO economy.items (world_id, item_id, owner_id, slot) VALUES (@world, 417, 1, 0);
                INSERT INTO economy.trade_agreements
                    (world_id, agreement_id, seller_id, buyer_id, seller_approved, buyer_approved,
                     seller_version, buyer_version, item_id, item_version, target_slot, price)
                VALUES (@world, @agreement, 1, 2, true, true, 1, 1, 417, 1, 2, 30);
                INSERT INTO game.quest_runs (world_id, run_id, character_id, quest_id, version,
                                             eligible, reward_index, reward_id, quantity)
                VALUES (@world, @run, 1, 17, 1, true, 0, 901, 3), (@world, @other, 1, 17, 1, true, 0, 901, 3);
                """);
            return lab;
        }
        catch
        {
            await lab.DisposeAsync();
            throw;
        }
    }

    internal GameStore Failing(WriteStage fault) => new(Source)
    {
        Probe = stage => { if (stage == fault) throw new IOException($"Simulated failure at {fault}."); }
    };

    private NpgsqlCommand Command(NpgsqlConnection connection, string sql)
    {
        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("world", World);
        command.Parameters.AddWithValue("agreement", Agreement);
        command.Parameters.AddWithValue("run", Run);
        command.Parameters.AddWithValue("other", OtherRun);
        return command;
    }

    internal async Task ExecuteAsync(string sql)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var command = Command(connection, sql);
        await command.ExecuteNonQueryAsync();
    }

    internal async Task<T> ReadAsync<T>(string sql)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var command = Command(connection, sql);
        return (T)(await command.ExecuteScalarAsync() ?? throw new InvalidOperationException("No scalar result."));
    }

    public ValueTask DisposeAsync() => Source.DisposeAsync();
}
