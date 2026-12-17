using FourOpen.Game.Runtime;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TMap.Data;
using TMap.Server.Map;
using TMap.Server.Net;
using FourOpen.Mail;

namespace TMap.Server;

/// <summary>
/// Boots the map and binds both network planes and the one-second clock to one writer.
/// The legacy channel and the opt-in region host are mutually exclusive.
/// </summary>
public sealed class MapWorker : BackgroundService
{
    private readonly MapServerOptions _opt;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<MapWorker> _log;
    private readonly WolverineMailStore? _mail;

    private readonly MapShutdown? _shutdown;

    public MapWorker(IOptions<MapServerOptions> opt, ILoggerFactory loggerFactory, WolverineMailStore? mail = null,
        MapShutdown? shutdown = null)
    {
        _opt = opt.Value;
        _loggerFactory = loggerFactory;
        _log = loggerFactory.CreateLogger<MapWorker>();
        _mail = mail;
        _shutdown = shutdown;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_opt.ControlPort is < 0 or > 65535 || _opt.ControlPort == _opt.Port)
            throw new InvalidOperationException("ControlPort must be 0 (disabled) or a separate TCP port.");
        using var controlTls = _opt.ControlPort == 0 ? null : new Security.TlsPeerAuthenticator(_opt.ControlTls);
        // Must run before anything reads Channels: the config binder appends array elements to the
        // property's default, so the bound list can carry duplicates. See MapServerOptions.Normalize.
        _opt.Normalize();

        _log.LogInformation("TMapSvr.Net starting (group {Group}, server {Server}, port {Port}).",
            _opt.GroupId, _opt.ServerId, _opt.Port);

        // --- DB (best-effort; the map runs DB-free when unconfigured/unreachable) ---
        GameDatabase? gameDb = null;
        if (!string.IsNullOrWhiteSpace(_opt.Db.GameConnectionString))
        {
            try
            {
                gameDb = new GameDatabase(_opt.Db.GameConnectionString, _opt.Db.GlobalConnectionString);
                await gameDb.PingAsync(stoppingToken);
                _log.LogInformation("Game DB connected.");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Game DB unavailable at startup; continuing DB-free.");
                gameDb = null;
            }
        }
        else
        {
            _log.LogInformation("No game connection string configured; running DB-free.");
        }

        // --- template charts (item + magic), loaded once; empty ⇒ raw values / no drop-unknown-template ---
        var templates = new TemplateStore();
        if (gameDb is not null)
        {
            try
            {
                templates = await gameDb.LoadTemplatesAsync(stoppingToken);
                _log.LogInformation(
                    "Loaded {Items} item templates, {Magics} magic templates, {Formulas} formulas, {Classes} classes, {Races} races.",
                    templates.Items.Count, templates.Magics.Count, templates.Formulas.Count,
                    templates.Classes.Count, templates.Races.Count);

                // The AI-script summary gets its own line — whether TAICHART actually has rows is
                // the difference between monsters running their real scripted behaviour and silently falling
                // back to the built-in roam/chase sweep, and that is otherwise invisible at runtime.
                if (templates.AiScripts.Count > 0)
                    _log.LogInformation(
                        "Loaded {Scripts} AI scripts ({Bindings} trigger bindings); {Aggressive} engage on sight (AT_ENTERLB → ChgHost/ChgMode).",
                        templates.AiScripts.Count,
                        templates.AiScripts.Values.Sum(s => s.BindingCount),
                        templates.AiScripts.Values.Count(s => s.IsAggressive));
                else
                    _log.LogWarning(
                        "No TAICHART rows loaded — monsters fall back to the built-in roam/chase sweep and none auto-aggro.");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Template chart load failed; item RefineMax/magic values fall back to raw stored values.");
            }
        }

        var state = new MapState(_opt.GroupId);
        var worldLink = new WorldLink(_opt.WorldIp, _opt.WorldPort, _loggerFactory.CreateLogger<WorldLink>(), _opt.WorldTls);
        var service = new MapService(_opt, state, worldLink, gameDb, templates, _loggerFactory.CreateLogger<MapService>());
        if (gameDb is not null)
        {
            var mail = _mail ?? throw new InvalidOperationException("Configured SQL mail requires Wolverine.");
            service.PostStore = mail; service.QuestPostStore = mail; service.OperatorPostStore = mail;
            service.OperatorPostEnqueue = mail.Enqueue;
            service.LegacyOperatorPostForward = mail.ForwardLegacyIntentAsync;
            service.WelcomeMailStore = gameDb;
        }
        using var saveQueue = service.OpenSaveQueue();
        await service.VerifyOperatorPostStorageAsync(); // migration 045 is required before any new reward can be accepted
        await service.RecoverPendingSavesAsync(); // before auction state, world registration or client acceptance
        await service.VerifyWelcomeMailStorageAsync(); // migration 048: no silently missing first-entry records
        await service.RecoverWelcomeMailAsync();
        // A configured DB failure must not silently turn off account protection via the DB-free game fallback.
        if (gameDb is null && (!string.IsNullOrWhiteSpace(_opt.Db.GameConnectionString) || !string.IsNullOrWhiteSpace(_opt.Db.GlobalConnectionString)))
            service.SecurityCodeStore = new GameDatabase(
                string.IsNullOrWhiteSpace(_opt.Db.GameConnectionString) ? _opt.Db.GlobalConnectionString : _opt.Db.GameConnectionString,
                _opt.Db.GlobalConnectionString);
        service.InitMonsterSpawns(); // build the SE_DEFAULT spawn points (empty when the charts aren't loaded)
        service.InitNpcs();          // build the NPC registry + shop stock (empty when the charts aren't loaded)
        service.InitTerritories();   // the forts, castles, missions and sky garden (MapService.Territory.cs)
        service.InitSwitches();      // build the per-channel map switches + gates (empty when the charts aren't loaded)
        service.InitQuests();        // build the quest trigger index (empty when the charts aren't loaded)
        await service.InitItemIdSeedAsync(); // seed the per-server item-id counter (enables inventory save; no-op DB-free)
        service.AuctionEnabled = _opt.AuctionEnabled;
        await service.LoadAuctionsAsync();   // the auction house's lots (MapService.Auction.cs; no-op DB-free)

        using var links = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        try
        {
            if (_opt.UseRegionRuntime)
            {
                const int connections = 1024;
                await using var runtime = new RegionRuntime(RegionConnections.Limits(connections));
                using var map = MapRegion.ForServer(runtime, _opt, service, stoppingToken, _log);
                using var stopTimers = links.Token.Register(runtime.CompleteTimers);
                var inputs = new RegionConnections(map, service, connections);
                _log.LogInformation("Local region runtime active for {Region}.", map.Loop.Key);
                // Even without a managed shutdown, wait for the last disconnect producer.
                try
                {
                    await RunLinksAsync(worldLink, controlTls, inputs.ConnectAsync, inputs.SendAsync,
                        _shutdown ?? new MapShutdown(), links, map.Loop.Faulted);
                }
                finally
                {
                    await runtime.StopAsync();
                    _log.LogInformation("Region drained {Stats}.", map.Loop.Stats);
                }
            }
            else
            {
                var batch = Channel.CreateUnbounded<BatchItem>(new UnboundedChannelOptions { SingleReader = true });
                var reader = RunBatchAsync(batch.Reader, service, stoppingToken);
                var timer = RunTimerAsync(batch.Writer, links.Token);
                try
                {
                    await RunLinksAsync(worldLink, controlTls, service.OnClientConnectedAsync,
                        item => batch.Writer.WriteAsync(item), _shutdown, links);
                }
                finally
                {
                    await timer;
                    batch.Writer.TryComplete();
                    await reader;
                }
            }
        }
        catch
        {
            _shutdown?.RecordFailure();
            throw;
        }

        if (_shutdown == null) await service.SaveAllCharDataAsync();
        else await _shutdown.Flush(service.SaveAllCharDataAsync, saveQueue != null, stoppingToken);
        _log.LogInformation("TMapSvr.Net stopped.");
    }

    private async Task RunLinksAsync(WorldLink world, Security.IPeerAuthenticator? controlTls,
        Func<ClientConnection, ValueTask> connected, Func<BatchItem, ValueTask> send,
        MapShutdown? shutdown, CancellationTokenSource links, Task<Exception>? fault = null)
    {
        Task Listen(int port, Security.IPeerAuthenticator? control) => new ClientListener(
            _loggerFactory.CreateLogger<ClientListener>())
        {
            NoCrypt = control == null && _opt.NoCrypt, Shutdown = shutdown, ControlAuthenticator = control
        }.ListenAsync(port,
            (conn, packet) => send(BatchItem.ClientPacket((ClientSession)conn.State!, packet)),
            connected, conn => send(BatchItem.ClientDisconnected(conn.State as ClientSession)), links.Token);

        var producers = new List<Task>
        {
            world.RunAsync(() => send(BatchItem.WorldConnected()), packet => send(BatchItem.WorldPacket(packet)),
                () => send(BatchItem.WorldDisconnected()), links.Token),
            Listen(_opt.Port, null)
        };
        if (controlTls != null) producers.Add(Listen(_opt.ControlPort, controlTls));
        // A failed bind or a quarantined writer must not leave the other listeners running.
        if (fault != null) await Task.WhenAny(Task.WhenAny(producers), fault);
        else await Task.WhenAny(producers);
        await links.CancelAsync();
        await Task.WhenAll(producers);
    }

    private async Task RunBatchAsync(ChannelReader<BatchItem> reader, MapService service, CancellationToken token)
    {
        await foreach (var item in reader.ReadAllAsync(CancellationToken.None))
        {
            try
            {
                await item.DispatchAsync(service, token);
            }
            catch (Exception ex)
            {
                if (item.Kind == BatchKind.ClientDisconnected || token.IsCancellationRequested)
                    _shutdown?.RecordFailure();
                _log.LogError(ex, "Batch item {Kind} failed.", item.Kind);
            }
            // Managed shutdown waits for writer completion, including every pending disconnect.
            if (_shutdown == null && token.IsCancellationRequested && !reader.TryPeek(out _)) break;
        }
    }

    private static async Task RunTimerAsync(ChannelWriter<BatchItem> writer, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
                await writer.WriteAsync(BatchItem.Timer());
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}

internal enum BatchKind { Tick, ClientPacket, ClientDisconnected, WorldConnected, WorldPacket, WorldDisconnected }

/// <summary>A single unit of serialized work on the batch task.</summary>
internal readonly record struct BatchItem(BatchKind Kind, ClientSession? Session, byte[]? Packet)
{
    public static BatchItem Timer() => new(BatchKind.Tick, null, null);
    public static BatchItem ClientPacket(ClientSession s, byte[] p) => new(BatchKind.ClientPacket, s, p);
    public static BatchItem ClientDisconnected(ClientSession? s) => new(BatchKind.ClientDisconnected, s, null);
    public static BatchItem WorldConnected() => new(BatchKind.WorldConnected, null, null);
    public static BatchItem WorldPacket(byte[] p) => new(BatchKind.WorldPacket, null, p);
    public static BatchItem WorldDisconnected() => new(BatchKind.WorldDisconnected, null, null);

    internal async ValueTask DispatchAsync(MapService service, CancellationToken stopping, RegionTurn? turn = null)
    {
        switch (Kind)
        {
            case BatchKind.Tick: await service.OnTimerAsync(); break;
            case BatchKind.ClientPacket: await service.DispatchClientTurnAsync(Session!, Packet!, turn); break;
            case BatchKind.ClientDisconnected:
                // Preserve world recovery on shutdown. Do not send an explicit logout first.
                if (stopping.IsCancellationRequested && service.WorldReady) service.OnWorldDisconnect();
                if (Session != null) await service.OnClientDisconnectAsync(Session);
                break;
            case BatchKind.WorldConnected: await service.OnWorldConnectedAsync(); break;
            case BatchKind.WorldPacket: await service.DispatchWorldTurnAsync(Packet!, turn); break;
            case BatchKind.WorldDisconnected: service.OnWorldDisconnect(); break;
        }
    }
}
