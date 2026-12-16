using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Orchestrator.Protocol;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FourOpen.Admin.Desktop;

internal sealed record ChannelInfo(RealmChannel Channel, byte[]? Hosts)
{
    internal string Name => string.IsNullOrWhiteSpace(Channel.Name) ? $"Kanál {Channel.Id}" : Channel.Name;
    internal bool Conflict => Channel.Status != 2 && Hosts is { Length: 0 };
    // Same strict limits as LoginService.ComputeStatus.
    internal string Status => Channel.Status == 2 ? "Uspán" : Conflict ? "Prověřit" :
        Channel.Users > Channel.Full ? "Plný" : Channel.Users > Channel.Busy ? "Vytížený" : "Volný";
}

internal sealed record PlayerPoint(DateTimeOffset Time, uint Players);

public sealed partial class RealmPanel : ObservableObject
{
    [ObservableProperty] private bool available;
    internal MonitoringFrame? Frame { get; private set; }
    internal byte Group { get; private set; }
    internal byte[] Groups { get; private set; } = [];
    internal ServiceRowViewModel[] Rows { get; private set; } = [];
    internal RealmDirectory? Directory { get; private set; }
    internal ChannelInfo[] Channels { get; private set; } = [];
    internal bool Live => Frame?.Source == MonitoringSource.Live;
    internal uint? Players { get; private set; }
    internal string Instance { get; private set; } = "";
    internal string Name(byte id) => _names.GetValueOrDefault(id) ??
        (Frame?.Groups.GetValueOrDefault(id) is { Length: > 0 } name ? name : $"Skupina {id}");
    internal string Status { get; private set; } = "";
    private readonly Dictionary<byte, string> _names = [];
    private readonly Dictionary<byte, List<PlayerPoint>> _series = [];
    internal IReadOnlyList<PlayerPoint> Points => _series.GetValueOrDefault(Group) ?? [];
    private SessionContext _context;
    // One directory cache for the entire authorized session, including servers not open in the UI.
    private sealed class Entry
    {
        public DateTimeOffset Due;
        public CancellationTokenSource? Pending;
        public RealmDirectory? Directory;
        public string Error = "";
        public ChannelInfo[] Channels = [];
        public void Cancel() { Pending?.Cancel(); Pending = null; }
    }

    private readonly Dictionary<byte, Entry> _entries = [];
    internal IEnumerable<(byte Group, ChannelInfo Info)> Conflicts =>
        _entries.SelectMany(e => e.Value.Channels.Where(c => c.Conflict).Select(c => (e.Key, c)));
    internal bool Unverified(byte group) => !_entries.TryGetValue(group, out var entry) ||
        entry.Directory?.ChannelState != DirectoryState.Current ||
        entry.Channels.Any(c => c.Channel.Status != 2 && c.Hosts == null);

    internal RealmSummary? Summary(byte group)
    {
        if (_entries.GetValueOrDefault(group)?.Directory is not { ChannelState: DirectoryState.Current } data) return null;
        var active = data.Channels.Where(c => c.Status is not (0 or 2)).ToArray();
        return new(data.Name, data.CapturedAt, active.Length,
            active.Length > 0 && active.All(c => c.Full > 0) ? active.Sum(c => (long)c.Full) : null);
    }

    internal void Select(byte id)
    {
        if (Groups.Contains(id)) Group = id;
    }

    private void Invalidate()
    {
        foreach (var e in _entries.Values) e.Cancel();
        _entries.Clear();
        Directory = null;
        Channels = [];
        Status = "";
    }

    internal void Clear()
    {
        Invalidate();
        _names.Clear();
        _series.Clear();
        Players = null;
        Frame = null;
        Rows = [];
        Groups = [];
        Group = 0;
        Available = false;
    }

    internal static bool CanRead(IDesktopAdminSession session, byte group) =>
        session is IRealmReader reader ? reader.AllowsRealmGroup(group) :
            (session as IServiceManagement)?.AllowsServiceGroup(group) != false;

    internal void Update(IDesktopAdminSession session, MonitoringFrame frame, Workspace workspace)
    {
        var ctx = SessionContext.From(frame);
        if (_context != ctx)
        {
            if (_context.Generation != ctx.Generation || _context.ServerEpoch != ctx.ServerEpoch)
            {
                _series.Clear();
                _names.Clear();
            }
            Invalidate();
            _context = ctx;
        }
        Instance = (session as AdminSessionV2)?.SelectedAgent?.Name ?? workspace.EnvironmentLabel;
        Frame = frame;
        bool Allowed(byte id) => CanRead(session, id);
        Groups = frame.Services.Values.Where(x => x.GroupId > 0 && Allowed(x.GroupId) && x.TypeId == Proto.SVRGRP_WORLDSVR)
            .Select(x => x.GroupId).Distinct().Order().ToArray();
        foreach (var id in _series.Keys.Concat(_names.Keys).Except(Groups).ToArray())
        {
            _series.Remove(id);
            _names.Remove(id);
        }
        foreach (var id in _entries.Keys.Except(Groups).ToArray())
        {
            _entries[id].Cancel();
            _entries.Remove(id);
        }
        if (!Groups.Contains(Group)) Group = Groups.FirstOrDefault();
        Available = Group != 0;
        if (!Available) { Clear(); return; }
        Rows = workspace.Services.AllServices.Where(r => r.GroupId == Group || r.GroupId == 0 && Allowed(0))
            .OrderByDescending(r => r.GroupId).ThenBy(r => r.Id).ToArray();
        var worlds = frame.Services.Values.Where(x => x.TypeId == Proto.SVRGRP_WORLDSVR).ToLookup(x => x.GroupId);
        Service? SingleWorld(byte id) => worlds[id].Take(2).ToArray() is [var one] ? one : null;
        var world = SingleWorld(Group);
        Players = InstancePopulation.Read(frame, [Group]).Total;
        if (Players != null && world != null && frame.Samples.TryGetValue(world.Id, out var sample))
        {
            if (!_series.TryGetValue(Group, out var series)) _series[Group] = series = [];
            if (series.Count == 0 || sample.ReceivedAt - series[^1].Time >= TimeSpan.FromMinutes(1))
            {
                series.Add(new(sample.ReceivedAt, sample.Users));
                series.RemoveAll(p => sample.ReceivedAt - p.Time > TimeSpan.FromDays(7));
            }
        }
        if (!Live || session is not IRealmReader { SupportsRealms: true } reader)
        {
            Invalidate();
            Status = !Live ? "Čekáme na obnovení spojení." : "Pro zobrazení těchto údajů aktualizujte Orchestrator.";
            return;
        }

        foreach (byte group in Groups) _entries.TryAdd(group, new());
        // At most one new read per tick, with one extra in-flight slot for navigation.
        var now = frame.ServerNow;
        if (_entries.Values.Count(e => e.Pending != null) < 2)
        {
            var id = Groups.Where(g => _entries[g].Pending == null && _entries[g].Due <= now)
                .OrderByDescending(g => g == Group && _entries[g].Directory == null)
                .ThenBy(g => _entries[g].Due).FirstOrDefault();
            if (id != 0)
            {
                var e = _entries[id];
                e.Due = now.AddSeconds(15);
                e.Pending = new();
                _ = Load(reader, session, ctx, id, e, e.Pending);
            }
        }
        foreach (var (group, e) in _entries)
        {
            if (e.Directory is { } data && (data.CapturedAt > now.AddSeconds(3) || now - data.CapturedAt > TimeSpan.FromSeconds(30)))
            {
                e.Directory = null;
                e.Error = "Údaje již nejsou aktuální. Čekáme na nové měření.";
            }
            var hosting = e.Directory?.ChannelState == DirectoryState.Current && SingleWorld(group) is { } server
                ? Hosting(frame, server) : null;
            e.Channels = e.Directory?.Channels.Select(ch => new ChannelInfo(ch,
                hosting?.Where(m => m.Channels!.Contains(ch.Id)).Select(m => m.InstanceId).ToArray())).ToArray() ?? [];
        }
        var selected = _entries[Group];
        Directory = selected.Directory;
        Channels = selected.Channels;
        Status = Directory != null ? "" : selected.Error.Length > 0 ? selected.Error : "Načítáme údaje serveru…";
    }

    // Only a complete, fresh match of the configured and registered maps can prove absence.
    internal static WorldMapRegistration[]? Hosting(MonitoringFrame frame, Service world)
    {
        var maps = frame.Services.Values.Where(s => s.GroupId == world.GroupId && s.TypeId == Proto.SVRGRP_MAPSVR).ToArray();
        if (maps.Length == 0 || !frame.Samples.TryGetValue(world.Id, out var sample) ||
            sample.RegisteredMaps is not { } list || list.Length != maps.Length ||
            list.Any(m => m.Channels == null) || maps.Select(m => m.InstanceId).Distinct().Count() != maps.Length ||
            maps.Any(m => MapRegistration.Read(frame, m, world).State != CheckState.Satisfied)) return null;
        return list;
    }

    private async Task Load(IRealmReader reader, IDesktopAdminSession session, SessionContext ctx, byte group, Entry entry,
        CancellationTokenSource pending)
    {
        try
        {
            var data = await reader.GetRealmAsync(group, pending.Token);
            if (entry.Pending != pending || !ctx.IsCurrent(session) ||
                !session.Permissions.Contains("services.read") || data.Group != group ||
                !CanRead(session, group)) return;
            var now = session.ReadMonitoring().ServerNow;
            if (data.CapturedAt > now.AddSeconds(3) || now - data.CapturedAt > TimeSpan.FromSeconds(30))
            {
                entry.Directory = null;
                entry.Error = "Údaje již nejsou aktuální. Čekáme na nové měření.";
                return;
            }
            entry.Directory = data;
            if (!string.IsNullOrWhiteSpace(data.Name)) _names[group] = data.Name;
            entry.Error = "";
        }
        catch (Exception ex) when (ex is ControlException or OperationCanceledException or IOException
            or InvalidOperationException or InvalidDataException or Microsoft.AspNetCore.SignalR.HubException
            or System.Net.WebSockets.WebSocketException or TimeoutException)
        {
            if (entry.Pending != pending) return;
            entry.Directory = null;
            entry.Error = "Údaje se nepodařilo načíst. Další pokus proběhne automaticky.";
        }
        finally
        {
            if (entry.Pending == pending) entry.Pending = null;
            pending.Dispose();
        }
    }
}
