using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Control.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed record ServiceRow(string Group, string Name, string Type, string Id, bool Connected);
public sealed record HistoryRow(Guid Id, string Status, string Detail, bool Pending)
{
    public string Caption => Describe(Status);
    internal static string Describe(string state) => state switch
    {
        "Sent" => "Odesláno", "Partial" => "Částečně", "Failed" => "Neúspěšné",
        "Unknown" => "Nejistý výsledek", "Rejected" => "Odmítnuto", "Accepted" => "Přijato",
        "Unavailable" => "Nedostupná služba", "NotSent" => "Neodesláno", _ => state
    };
}

public sealed record ItemRow(string World, string Id, string Name, string State);

public sealed partial class Workspace : ObservableObject
{
    private readonly CancellationTokenSource _stop = new();
    private IGameAdminSession? _session;
    private AnnouncementPreview? _plan;
    private long _generation;
    private long _revision = -1;
    private bool _refreshPending;
    internal event Action? SignedOut;

    public string? EnvironmentName { get; init; }
    [ObservableProperty] private string endpoint = "";
    [ObservableProperty] private string message = "";
    [ObservableProperty] private bool signedIn;
    [ObservableProperty] private bool busy;
    [ObservableProperty] private bool live;
    [ObservableProperty] private string lastSeen = "";
    [ObservableProperty] private string summary = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VisibleServices))] private ServiceRow[] services = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VisibleServices))] private string filter = "";
    public ServiceRow[] VisibleServices
    {
        get
        {
            string query = Filter.Trim();
            bool Includes(string value) => value.Contains(query, StringComparison.OrdinalIgnoreCase);
            return query.Length == 0 ? Services : Services.Where(s =>
                Includes(s.Group) || Includes(s.Id) || Includes(s.Name) || Includes(s.Type)).ToArray();
        }
    }
    [ObservableProperty] private bool canSearch;
    [ObservableProperty] private bool canAnnounce;
    [ObservableProperty] private bool canBroadcast;
    [ObservableProperty] private bool canRead;
    [ObservableProperty] private string group = "";
    [ObservableProperty] private string itemId = "";
    [ObservableProperty] private string itemName = "";
    [ObservableProperty] private ItemRow[] matches = [];
    [ObservableProperty] private string text = "";
    [ObservableProperty] private bool allGroups;
    [ObservableProperty] private string previewText = "";
    [ObservableProperty] private string[] recipients = [];
    [ObservableProperty] private string validUntil = "";
    [ObservableProperty] private bool ready;
    [ObservableProperty] private string operationId = "";
    [ObservableProperty] private int page;
    public ObservableCollection<HistoryRow> History { get; } = [];

    partial void OnGroupChanged(string value) { Invalidate(); Matches = []; }
    partial void OnTextChanged(string value) => Invalidate();
    partial void OnAllGroupsChanged(bool value) => Invalidate();

    private void Invalidate()
    {
        Ready = false;
        _plan = null;
        PreviewText = ValidUntil = "";
        Recipients = [];
    }

    internal async Task Attach(IGameAdminSession session)
    {
        _session = session;
        SignedIn = true;
        Message = "";
        await Tick();
    }

    internal async Task Tick()
    {
        if (_session is not { } session) return;
        if (session.Completion.IsCompleted)
        {
            if (!Busy) { await Logout(); Message = "Relace skončila. Přihlaste se znovu."; }
            return;
        }
        if (session.LiveSnapshot is not { } current)
        {
            Live = false;
            Invalidate();
            return;
        }
        if (!Live || _generation != session.Generation)
        {
            _refreshPending = true;
            _generation = session.Generation;
            _revision = -1;
            Invalidate();
            CanSearch = session.Permissions.Contains("items.search");
            CanRead = session.Permissions.Contains("game.operations.read.own");
            CanAnnounce = CanRead && session.Permissions.Contains("announcements.send");
            CanBroadcast = CanAnnounce && session.Permissions.Contains("announcements.send.all");
            if (Page == 1 && !CanSearch || Page == 2 && !CanAnnounce || Page == 3 && !CanRead) Page = 0;
            if (!CanBroadcast) AllGroups = false;
            Live = true;
        }
        if (current.Revision != _revision)
        {
            _revision = current.Revision;
            LastSeen = $"Poslední snímek  {current.StatusReceivedAt.ToLocalTime():HH:mm:ss}";
            var state = session.State;
            string Label(NamedItem[] items, byte id) => items.FirstOrDefault(x => x.Id == id)?.Name ?? id.ToString();
            var rows = state.Services.OrderBy(s => s.GroupId).ThenBy(s => s.Id).Select(s => new ServiceRow(
                $"{s.GroupId}   {Label(state.Groups, s.GroupId)}", s.Name, Label(state.ServiceTypes, s.TypeId),
                s.Id.ToString(), s.LinkState == "Connected")).ToArray();
            if (!rows.SequenceEqual(Services)) Services = rows;
            Summary = $"Připojené služby   {rows.Count(r => r.Connected)} / {rows.Length}";
        }
        if (_plan?.ExpiresUtc <= DateTimeOffset.UtcNow)
        {
            Invalidate();
            Message = "Platnost náhledu skončila. Vytvořte nový náhled.";
        }
        if (_refreshPending && !Busy && CanRead)
        {
            _refreshPending = false;
            foreach (var row in History.Where(r => r.Pending).ToArray())
                await Run(async s => Record(await s.GetGameOperationAsync(row.Id, _stop.Token)));
        }
    }

    private async Task Run(Func<IGameAdminSession, Task> action)
    {
        if (Busy || !Live || _session?.LiveSnapshot == null) return;
        Busy = true;
        Message = "";
        try { await action(_session); }
        catch (ControlException ex)
        {
            Message = ex.Code switch
            {
                "InvalidRequest" => "Zkontrolujte cíl, délku a znaky Latin-1.",
                "Forbidden" => "Chybí oprávnění k této akci nebo skupině.",
                "NoTargets" or "WorldUnavailable" => "Ve skupině není dostupný cíl.",
                "NotFound" => "Operace nebyla nalezena.",
                "PreviewExpired" => "Vytvořte nový náhled.",
                _ => ex.Code
            };
        }
        catch { Message = "Odpověď se nepodařilo potvrdit. Stav zápisu ověřte v operacích."; }
        finally { Busy = false; }
    }

    private byte? SelectedGroup() => byte.TryParse(Group, out var id) && id > 0 ? id : null;

    [RelayCommand]
    private Task Find() => Run(async s =>
    {
        if (!CanSearch || SelectedGroup() is not { } groupId ||
            !ushort.TryParse(string.IsNullOrWhiteSpace(ItemId) ? "0" : ItemId, out var item) ||
            item == 0 && string.IsNullOrWhiteSpace(ItemName))
        {
            Message = "Vyplňte číslo skupiny a ID nebo název předmětu.";
            return;
        }
        Matches = [];
        var result = await s.FindItemsAsync(new(Guid.NewGuid(), groupId, item, ItemName), _stop.Token);
        Matches = result.Worlds.SelectMany(w => w.Items.Length > 0
            ? w.Items.Select(i => new ItemRow(w.ServiceId.ToString(), i.ItemId.ToString(), i.Name, i.InitialState.ToString()))
            : new[] { new ItemRow(w.ServiceId.ToString(), "—", w.Outcome switch
                {
                    "EmptyUnverified" => "Prázdný výsledek bez ověření databáze",
                    "Timeout" => "Časový limit vypršel",
                    "Unavailable" => "Služba není dostupná",
                    "Disconnected" => "Spojení přerušeno",
                    "Malformed" => "Neplatná odpověď",
                    "TooManyItems" => "Příliš mnoho položek",
                    _ => w.Outcome
                }, "—") }).ToArray();
    });

    [RelayCommand]
    private Task Preview() => Run(async s =>
    {
        Invalidate();
        if (!CanAnnounce || AllGroups && !CanBroadcast || !AllGroups && SelectedGroup() == null ||
            string.IsNullOrWhiteSpace(Text) || Text.Length > 1024 || Text.Any(c => c > 255 || char.IsControl(c)))
        {
            Message = "Zvolte cíl a zadejte zprávu s nejvýše 1 024 znaky Latin-1.";
            return;
        }
        var generation = s.Generation;
        var query = new PreviewAnnouncementQuery(Guid.NewGuid(), AllGroups ? null : SelectedGroup(), AllGroups, Text);
        var plan = await s.PreviewAnnouncementAsync(query, _stop.Token);
        if (!Live || s.LiveSnapshot == null || generation != s.Generation || query.Text != Text ||
            query.AllGroups != AllGroups || !AllGroups && query.GroupId != SelectedGroup()) return;
        _plan = plan;
        PreviewText = plan.Text;
        Recipients = plan.Targets.Select(Label).ToArray();
        ValidUntil = $"Platí do {plan.ExpiresUtc.ToLocalTime():HH:mm:ss}";
        Ready = plan.Targets.Any(t => t.ServiceId.HasValue);
    });

    private static string Label(AnnouncementTarget t) =>
        $"Skupina {t.GroupId}    ·    " + (t.ServiceId.HasValue ? $"{t.Kind} {t.ServiceId}" : "Nedostupná");

    private void Record(GameOperation result)
    {
        var old = History.FirstOrDefault(h => h.Id == result.OperationId);
        if (old != null) History.Remove(old);
        History.Insert(0, new(result.OperationId, result.State,
            (result.ReasonCode == null ? "" : result.ReasonCode + "\n") +
            string.Join("\n", result.Deliveries.Select(d => $"{Label(d.Target)}    ·    {HistoryRow.Describe(d.Outcome)}")),
            result.State == "Accepted"));
    }

    [RelayCommand]
    private Task Confirm() => Run(async s =>
    {
        if (!CanAnnounce || !Ready || _plan is not { } plan || plan.ExpiresUtc <= DateTimeOffset.UtcNow ||
            _generation != s.Generation) { Invalidate(); return; }
        Invalidate();
        var id = Guid.NewGuid();
        OperationId = id.ToString();
        History.Insert(0, new(id, "Čeká na výsledek", "", true));
        Page = 3;
        Record(await s.SendAnnouncementAsync(new(Guid.NewGuid(), id, plan.PreviewId), _stop.Token));
    });

    [RelayCommand]
    private Task Inspect() => Run(async s =>
    {
        if (CanRead && Guid.TryParse(OperationId, out var id)) Record(await s.GetGameOperationAsync(id, _stop.Token));
        else Message = "Zadejte platný identifikátor operace.";
    });

    [RelayCommand]
    private async Task Logout()
    {
        if (_session is not { } session) return;
        _session = null;
        SignedIn = Live = false;
        Page = 0;
        History.Clear();
        Services = [];
        Matches = [];
        Message = Filter = ItemId = ItemName = Text = Group = OperationId = LastSeen = Summary = "";
        AllGroups = false;
        Invalidate();
        try { await session.DisposeAsync(); }
        catch { Message = "Spojení bylo ukončeno."; }
        if (!_stop.IsCancellationRequested) SignedOut?.Invoke();
    }

    internal async Task Close()
    {
        _stop.Cancel();
        await Logout();
    }
}
