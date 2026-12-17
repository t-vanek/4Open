using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Threading.Channels;
using FourOpen.Game;
using FourOpen.Game.Runtime;
using MapVisibility;
using Microsoft.Extensions.Logging;
using TBot;
using TMap.Data;
using TMap.Protocol;
using TMap.Server;
using TMap.Server.Map;
using TMap.Server.Net;
using ClientPacket = TLogin.Protocol.PacketReader;
using ClientWriter = TLogin.Protocol.PacketWriter;

if (!OperatingSystem.IsLinux() || !File.Exists("/.dockerenv") ||
    NetworkInterface.GetAllNetworkInterfaces().Any(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
    throw new InvalidOperationException("Run the isolated test through scripts/MapVisibility/run.py.");

using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(1));
var token = lifetime.Token;
using var logs = LoggerFactory.Create(b => b.AddSimpleConsole(c => c.SingleLine = true));
var fixture = new WorldFixture();
var opt = fixture.Options;
var link = new WorldLink(opt.WorldIp, opt.WorldPort, logs.CreateLogger<WorldLink>(), opt.WorldTls);
var state = new MapState(opt.GroupId);
var entries = new TestEntries();
var map = new MapService(opt, state, link, null, new TemplateStore(), logs.CreateLogger<MapService>(), entries);
var listener = new ClientListener(logs.CreateLogger<ClientListener>()) { Shutdown = new MapShutdown() };

// Process all map mutations in one sequence, including the test setup. No periodic ticks in S1.
var mode = args.SingleOrDefault() ?? "channel";
if (mode is not ("channel" or "region")) throw new ArgumentException("Expected channel or region.");
await using var runtime = mode == "region" ? new RegionRuntime(automaticTimers: false) : null;
using var region = runtime == null ? null : new MapRegion(runtime,
    new RegionKey(new EntitySpace(1, 0, GroupId: opt.GroupId), "visibility"), map, token, []);
runtime?.CompleteTimers();
var jobs = runtime == null ? Channel.CreateUnbounded<Func<Task>>() : null;
var events = Channel.CreateUnbounded<string>();
Task reader = region != null ? region.Loop.Faulted : Task.Run(async () =>
{
    await foreach (var job in jobs!.Reader.ReadAllAsync()) await job();
});
async ValueTask Queue(Func<Task> job)
{
    if (region == null) await jobs!.Writer.WriteAsync(job);
    else if (await region.Loop.PostAsync(_ => new ValueTask(job())) != Admission.Accepted)
        throw new InvalidOperationException("Setup refused.");
}

async ValueTask Dispatch(BatchItem item, Action after)
{
    if (region == null)
        await Queue(async () => { await item.DispatchAsync(map, token); after(); });
    else if (await region.SubmitAsync(item, after) != Admission.Accepted)
        throw new InvalidOperationException("Input refused.");
}
void Signal(string key) => events.Writer.TryWrite(key);

async Task<string> NextEvent()
{
    var next = events.Reader.ReadAsync(token).AsTask();
    if (await Task.WhenAny(reader, next) == reader)
    {
        if (region != null) throw await region.Loop.Faulted;
        await reader;
    }
    return await next;
}

async Task Expect(string key)
{
    var actual = await NextEvent();
    if (actual != key) throw new InvalidOperationException($"Expected {key}, received {actual}.");
}

var worldTask = link.RunAsync(
    () => Dispatch(BatchItem.WorldConnected(), () => Signal("up")),
    packet => Dispatch(BatchItem.WorldPacket(packet), () =>
    {
        if (PacketHeader.ReadId(packet) != Msg.MW_CONRESULT_REQ) return;
        var r = new PacketReader(packet);
        var id = r.ReadUInt32();
        var key = r.ReadUInt32();
        if (r.ReadByte() != 0 || state.FindByChar(id) is not { EntryValidated: true, IsMain: true } s ||
            s.Key != key || s.State is not (EnterState.Granted or EnterState.InGame))
            throw new InvalidDataException("Invalid grant.");
        Signal("grant " + id);
    }),
    () => Dispatch(BatchItem.WorldDisconnected(), () => Signal("down")),
    token);

var clientTask = listener.ListenAsync(opt.Port,
    (conn, packet) => Dispatch(BatchItem.ClientPacket((ClientSession)conn.State!, packet), () =>
    {
        var s = (ClientSession)conn.State!;
        var msg = PacketHeader.ReadId(packet);
        if (msg == Msg.CS_MONMOVE_REQ) Signal("driven");
        if (msg is not (Msg.CS_CONREADY_REQ or Msg.CS_MOVE_REQ)) return;
        if (!s.IsMain || s.State != EnterState.InGame || s.Grid is null || state.FindByChar(s.CharId) != s)
            throw new InvalidDataException("Invalid player placement.");
        Signal($"at {s.CharId} {s.Char!.PosX}");
    }),
    map.OnClientConnectedAsync,
    conn => Dispatch(BatchItem.ClientDisconnected((ClientSession)conn.State!), () =>
    {
        var s = (ClientSession)conn.State!;
        if (state.FindByChar(s.CharId) != null || s.Grid != null) throw new InvalidDataException("Stale player.");
        Signal("left " + s.CharId);
    }), token);

async Task<BotConnection> Join(uint id, uint key)
{
    var client = new BotConnection("127.0.0.1", opt.Port);
    entries.Add(id, key);
    client.Send(GamePackets.BuildConnect(Proto.ClientVersion, 1, 200 + id, id, key, client.LocalIpAsUInt(), 5816));
    var gotInfo = false;
    var gotGrant = false;
    while (!gotInfo || !gotGrant)
    {
        var p = client.Receive(TimeSpan.FromSeconds(5));
        if (p.Id == Msg.CS_CONNECT_ACK)
        {
            if (p.ReadByte() != 0 || gotGrant) throw new InvalidDataException("Connect refused or repeated.");
            gotGrant = true;
        }
        if (p.Id == Msg.CS_CHARINFO_ACK)
        {
            if (p.ReadUInt32() != id || gotInfo) throw new InvalidDataException("Unexpected character.");
            gotInfo = true;
        }
    }
    await Expect("grant " + id);
    client.Send(GamePackets.BuildConReady());
    await Expect($"at {id} 3663");
    return client;
}

// An echo on the same connection delimits the replies to the already processed step.
uint sequence = 0;
IEnumerable<ClientPacket> Replies(BotConnection client)
{
    var ping = new ClientWriter(Msg.CS_PINGMEASUREMENT_REQ);
    var marker = ++sequence;
    ping.WriteUInt32(marker);
    client.Send(ping);
    while (true)
    {
        var p = client.Receive(TimeSpan.FromSeconds(5));
        if (client.BadPackets != 0) throw new InvalidDataException("Bad checksum.");
        if (p.Id is Msg.CS_CONNECT_ACK or Msg.CS_CHARINFO_ACK) throw new InvalidDataException("Repeated login.");
        if (p.Id == Msg.CS_PINGMEASUREMENT_ACK)
        {
            if (p.ReadUInt32() != marker) throw new InvalidDataException("Unexpected ping response.");
            yield break;
        }
        yield return p;
    }
}

async Task Move(BotConnection client, uint id, int x)
{
    client.Send(GamePackets.BuildMove(0, x, 0, 32, 0, 90, 4, 4, 0, 0, 3));
    await Expect($"at {id} {x}");
}

void Check(BotConnection client, params string[] expected)
{
    var actual = new List<string>();
    foreach (var p in Replies(client))
    {
        if (p.Id is not (Msg.CS_ENTER_ACK or Msg.CS_LEAVE_ACK or Msg.CS_MOVE_ACK)) continue;
        var id = p.ReadUInt32();
        actual.Add(p.Id switch
        {
            Msg.CS_ENTER_ACK => $"ENTER {id} {client.LastPacket![^1]}",
            Msg.CS_LEAVE_ACK => $"LEAVE {id} {client.LastPacket![^1]}",
            _ => $"MOVE {id} {p.ReadFloat()}"
        });
    }
    if (!actual.SequenceEqual(expected))
        throw new InvalidDataException($"Expected [{string.Join(", ", expected)}], received [{string.Join(", ", actual)}].");
}

using var first = fixture.Start();
await Expect("up");
using var player = await Join(1, 101);
using var a = await Join(2, 102);
using var b = await Join(3, 103);
using var c = await Join(4, 104);
await Move(a, 2, 32);
await Move(b, 3, 96);
await Move(c, 4, 224);
await Move(player, 1, 96);
foreach (var conn in new[] { player, a, b, c }) _ = Replies(conn).Count();

async Task Forward(BotConnection mover)
{
    await Move(mover, 1, 128);
    Check(mover, "LEAVE 2 0", "ENTER 4 0");
    Check(a, "LEAVE 1 0");
    Check(b, "MOVE 1 128");
    Check(c, "ENTER 1 0", "MOVE 1 128");
}

await Forward(player);
first.Kill();
await first.WaitForExitAsync(token);
await Expect("down");
using var second = fixture.Start();
await Expect("up");
var recovered = new HashSet<string>();
for (int i = 0; i < 4; i++) recovered.Add(await NextEvent());
if (!recovered.SetEquals(["grant 1", "grant 2", "grant 3", "grant 4"]))
    throw new InvalidDataException("Missing characters on the new World.");
foreach (var conn in new[] { player, a, b, c }) Check(conn);
await Move(player, 1, 96);
Check(player, "LEAVE 4 0", "ENTER 2 0");
Check(a, "ENTER 1 0", "MOVE 1 96");
Check(b, "MOVE 1 96");
Check(c, "LEAVE 1 0");
Console.WriteLine("Four live sessions recovered after World restart.");

player.Dispose();
await Expect("left 1");
Check(a, "LEAVE 1 1");
Check(b, "LEAVE 1 1");
Check(c);
using var replacement = await Join(1, 901);
await Move(replacement, 1, 96);
Check(replacement, "ENTER 2 0", "ENTER 3 0");
Check(a, "ENTER 1 0", "MOVE 1 96");
Check(b, "ENTER 1 0", "MOVE 1 96");
Check(c);
await Forward(replacement);
Console.WriteLine("New session for the same character, correct visibility.");

// S1 uses fixed viewers at X = 32, 96, 160. The AI controller stays in the middle.
var clients = new[] { replacement, a, b, c };
await Move(c, 4, 160);
await Move(replacement, 1, 63);
foreach (var conn in clients) _ = Replies(conn).Count();
var mon = new Monster
{
    Id = 42, ChartId = 1, HostId = 1, Channel = 1, Level = 1, Hp = 100, MaxHp = 100,
    PosX = 63, StartX = 63, PosZ = 32, StartZ = 32, Status = 1
};
var rec = new RecallMon { Id = 42, ChartId = 1, OwnerId = 1, Channel = 1, Hp = 100, MaxHp = 100, PosX = 63, PosZ = 32 };

async Task Drive(byte kind, int x)
{
    var w = new ClientWriter(Msg.CS_MONMOVE_REQ);
    w.WriteUInt16(1); w.WriteUInt32(42); w.WriteByte(kind); w.WriteByte(1); w.WriteUInt16(0);
    w.WriteFloat(x); w.WriteFloat(0); w.WriteFloat(32); w.WriteUInt16(0); w.WriteUInt16(90);
    w.WriteByte(4); w.WriteByte(4); w.WriteByte(3);
    replacement.Send(w);
    await Expect("driven");
}

void CheckView(byte kind, int x)
{
    var sender = state.FindByChar(1)!;
    var actualX = kind == 1 ? sender.Char!.PosX : kind == Monster.OtMon ? mon.PosX : rec.PosX;
    if (actualX != x) throw new InvalidDataException($"Expected X = {x}, got {actualX}.");
    foreach (uint id in new uint[] { 2, 3, 4 })
    {
        var viewer = state.FindByChar(id)!;
        bool visible = kind switch
        {
            1 => state.Neighbors(viewer).Contains(sender),
            Monster.OtMon => state.MonstersInView(viewer).Contains(mon),
            _ => state.RecallsInView(viewer).Contains(rec)
        };
        bool expected = id == 2 ? x < 128 : id == 3 || x >= 64;
        if (visible != expected) throw new InvalidDataException($"View mismatch for {kind} at {x}, viewer {id}.");
    }
    if (kind == Monster.OtMon && rec.PosX != 63 || kind == RecallMon.OtRecall && mon.PosX != 63)
        throw new InvalidDataException("A move affected another object with the same number.");
}

var reference = File.ReadAllLines("/probe/S1.trace");
if (reference.Length != 76) throw new InvalidDataException("The P0 trace must contain 76 messages.");
var index = 0;
foreach (byte kind in new byte[] { 1, Monster.OtMon, RecallMon.OtRecall })
{
    if (kind == Monster.OtMon)
    {
        await Move(replacement, 1, 96);
        foreach (var conn in clients) _ = Replies(conn).Count();
        await Queue(() =>
        {
            state.AddMonster(mon);
            state.FindByChar(1)!.Char!.Recalls.Add(rec.Id, rec);
            state.AddRecall(rec);
            Signal("placed");
            return Task.CompletedTask;
        });
        await Expect("placed");
    }
    foreach (int x in new[] { 63, 64, 95, 127, 128, 127, 63 })
    {
        if (kind == 1) await Move(replacement, 1, x);
        else await Drive(kind, x);
        await Queue(() =>
        {
            CheckView(kind, x);
            Signal("checked");
            return Task.CompletedTask;
        });
        await Expect("checked");
        for (int i = 0; i < clients.Length; i++)
        {
            foreach (var p in Replies(clients[i]))
            {
                var label = p.Id switch
                {
                    Msg.CS_ENTER_ACK => "enter", Msg.CS_MOVE_ACK => "move", Msg.CS_LEAVE_ACK => "leave",
                    Msg.CS_ADDMON_ACK => "addMon", Msg.CS_DELMON_ACK => "delMon",
                    Msg.CS_ADDRECALLMON_ACK => "addSummon", Msg.CS_DELRECALLMON_ACK => "delSummon",
                    Msg.CS_MONMOVE_ACK => "monMove",
                    _ => throw new InvalidDataException($"Unexpected message {p.Id}.")
                };
                var body = clients[i].LastPacket!.AsSpan(PacketHeader.Size);
                var hash = Convert.ToHexString(SHA256.HashData(body));
                var line = $"TRACE {kind} {x} {i + 1} {label} {hash}";
                if (line != reference.ElementAtOrDefault(index))
                    throw new InvalidDataException($"S1 line {index + 1}, got {line}, expected {reference.ElementAtOrDefault(index)}.");
                index++;
            }
        }
    }
}
if (index != reference.Length) throw new InvalidDataException($"Received {index} of {reference.Length} messages.");

for (int i = 0; i < clients.Length; i++)
{
    clients[i].Dispose();
    await Expect("left " + (i + 1));
}
if (state.ByChar.Count != 0 || entries.Validated != 5 || entries.Entered != 9)
    throw new InvalidDataException("Unexpected registration counts.");
await lifetime.CancelAsync();
await Task.WhenAll(clientTask, worldTask);
if (runtime != null) await runtime.StopAsync();
else
{
    jobs!.Writer.Complete();
    await reader;
}
second.Kill();
await second.WaitForExitAsync();
Console.WriteLine($"S1 passed. All {index} messages match P0. Mode {mode}.");
