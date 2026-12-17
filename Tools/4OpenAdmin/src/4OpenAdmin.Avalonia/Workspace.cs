using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed record HistoryEffect(string Service, string Outcome, bool Attention);

public sealed record HistoryRow(Guid Id, string Status, string Detail, bool Pending, bool ServiceAction = false)
{
    internal string? TerminalAction { get; init; }
    internal string? TerminalDetail { get; init; }
    internal ServiceActionStep[] TerminalSteps { get; init; } = [];
    internal uint TargetId { get; init; }
    internal uint? FailedRestartId { get; init; }
    internal ServiceActionTarget[]? Targets { get; init; }
    public HistoryEffect[] Effects { get; init; } = [];
    public string Summary { get; init; } = Detail;
    public ServiceOperationProgress? Progress { get; init; }
    public string DisplayState => Progress?.RequiresReview == true ? "ReviewRequired" :
        Progress?.Verification?.Readiness == ServiceReadiness.Unverified ? "ReadinessUnknown" :
        Progress?.Verification?.Readiness.ToString() ?? (Pending && Status == "Applied" ? "Pending" : Status);
    public string Caption => Describe(DisplayState);
    public string Category => ServiceAction ? "Služby" : "Oznámení";
    internal static string Describe(string state) => state switch
    {
        "Pending" => "Ověřujeme provoz", "Ready" => "V provozu", "Stopped" => "Zastaveno",
        "Degraded" => "Omezený provoz", "ProcessOnly" => "Proces běží", "ReviewRequired" => "Vyžaduje kontrolu",
        "ReadinessUnknown" => "Provoz neověřen", "Verifying" => "Ověřujeme provoz",
        "Applied" => "Provedeno", "Sent" => "Odesláno", "Partial" => "Částečně", "Failed" => "Neúspěšné",
        "Unverified" => "Výsledek neověřen", "Unknown" => "Nejistý výsledek", "Rejected" => "Odmítnuto", "Accepted" => "Přijato",
        "Unavailable" => "Nedostupná služba", "NotSent" => "Neodesláno", _ => state
    };
}

public sealed record TargetGroup(byte Id, string Name)
{
    public override string ToString() => $"{Name} (#{Id})";
}

public sealed record ItemRow(string World, string Id, string Name, string State);

public sealed partial class Workspace : ObservableObject
{
    private readonly CancellationTokenSource _stop = new();
    private IDesktopAdminSession? _session;
    private AnnouncementPreview? _plan;
    private SessionContext _context;
    public ServicesViewModel Services { get; } = new();
    public SecurityPanel Security { get; } = new();
    public RealmPanel Realms { get; } = new();

    [RelayCommand]
    private void ShowRealm()
    {
        if (CanBrowse && !Reviewing) Navigate(Route);
    }

    internal void ChooseRealm(byte group)
    {
        // Use the same snapshot as Services.AllServices until the next monitoring tick.
        if (_session is not { } session || !session.Permissions.Contains("services.read") ||
            Realms.Frame is not { } frame || session.Generation != frame.Generation) return;
        if (Route.Area != DomainArea.Realm || Route.Group != group)
        {
            Navigate(new(DomainArea.Realm, Group: group));
            return;
        }
        Realms.Select(group);
        Realms.Update(session, frame, this);
        Notifications.Center.UpdateChannels(Realms);
    }

    public AgentPanel Agents { get; } = new();

    [RelayCommand]
    private void OpenAgents()
    {
        if (Agents.Supported) Page = 6;
    }
    public ConnectionPanel Connection { get; private set; } = new();
    private bool _refreshPending;
    internal event Action? SignedOut;

    internal const int TerminalPage = 8;
    [ObservableProperty] private bool terminalAvailable;
    public string? EnvironmentName { get; init; }
    public string EnvironmentLabel => string.IsNullOrWhiteSpace(EnvironmentName) ? "4Open" : EnvironmentName;
    [ObservableProperty] private string endpoint = "";
    [ObservableProperty] private string message = "";
    [ObservableProperty] private bool signedIn;
    [ObservableProperty] private bool busy;
    [ObservableProperty] private bool live;
    [ObservableProperty] private string lastSeen = "";
    [ObservableProperty] private bool canSearch;
    [ObservableProperty] private bool canAnnounce;
    [ObservableProperty] private bool canBroadcast;
    [ObservableProperty] private bool canRead;
    [ObservableProperty] private TargetGroup[] targetGroups = [];
    [ObservableProperty] private TargetGroup? itemGroup, announcementGroup;
    [ObservableProperty] private string encodingHint = "", recipientSummary = "";
    [ObservableProperty] private string resultHint = "Vyberte skupinu a zadejte ID nebo název předmětu.";
    [ObservableProperty] private string itemId = "";
    [ObservableProperty] private string itemName = "";
    [ObservableProperty] private ItemRow[] matches = [];
    [ObservableProperty] private bool resultsStale;

    partial void OnMatchesChanged(ItemRow[] value) => ResultsStale = false;
    [ObservableProperty] private string text = "";
    [ObservableProperty] private bool allGroups;
    [ObservableProperty] private string previewText = "";
    [ObservableProperty] private string[] recipients = [];
    [ObservableProperty] private string validUntil = "";
    [ObservableProperty] private bool ready;
    [ObservableProperty] private string operationId = "";
    [ObservableProperty] private int page;
    public ObservableCollection<HistoryRow> History { get; } = [];

    partial void OnItemGroupChanged(TargetGroup? value)
    {
        Matches = [];
        ResultHint = "Vyberte skupinu a zadejte ID nebo název předmětu.";
    }
    partial void OnAnnouncementGroupChanged(TargetGroup? value) => Invalidate();
    partial void OnTextChanged(string value)
    {
        Invalidate();
        var invalid = value.EnumerateRunes().Where(r => r.Value > 255 || System.Text.Rune.IsControl(r))
            .Distinct().Take(8).Select(r => System.Text.Rune.IsControl(r) ? $"U+{r.Value:X4}" : $"„{r}“");
        EncodingHint = string.Join(" ", invalid) is { Length: > 0 } chars
            ? $"Nahraďte znaky mimo povolenou sadu Latin-1  {chars}" : "";
    }
    partial void OnAllGroupsChanged(bool value) => Invalidate();

    private void Invalidate()
    {
        Ready = false;
        _plan = null;
        PreviewText = ValidUntil = RecipientSummary = "";
        Recipients = [];
    }

    internal async Task Attach(IDesktopAdminSession session)
    {
        _session = session;
        Security.Attach(session as IOperatorSecurity);
        Services.GroupByEnvironment();
        Services.PropertyChanged += SelectionChanged;
        Output.PropertyChanged += SelectionChanged;
        SignedIn = true;
        Message = "";
        await Tick();
    }

    internal async Task Tick()
    {
        if (_session is not { } session) return;
        if (session.Completion.IsCompleted)
        {
            Live = false;
            Agents.Synchronize(null, default, false);
            Security.Attach(null);
            Notifications.Reset();
            Output.Reset();
            CancelService();
            Services.Clear();
            Realms.Clear();
            ResetDomains();
            Invalidate();
            if (!Busy) { await Logout(); Message = "Relace skončila. Přihlaste se znovu."; }
            return;
        }
        var frame = session.ReadMonitoring();
        var context = SessionContext.From(frame);
        var changed = _context != context;
        if (changed && Matches.Length != 0) ResultsStale = true;
        CheckNavigation(session, frame, _context.Generation != context.Generation || _context.ServerEpoch != context.ServerEpoch);
        _context = context;
        Agents.Synchronize(session, context, Page == 6);
        if (Page == 6 && !Agents.Supported) Page = 0;
        Security.Synchronize(context, Page == 5);
        if (Page == 5 && !Security.Supported) Page = 0;
        Connection.Update(frame, session as IConnectionDiagnostics, Page == 4);
        var management = session as IServiceManagement;
        var monitoring = session.Permissions.Contains("services.read");
        Services.Update(frame, monitoring && management?.SupportsServicePlans == true ? session.Permissions : [], management,
            group => monitoring && CanSee(session, group));
        if (monitoring)
        {
            // The console uses the monitoring frame directly and needs no realm directory requests.
            if (Page != TerminalPage)
            {
                Realms.Update(session, frame, this);
                UpdateDomains(session, frame);
            }
        }
        else
        {
            if (Realms.Available) Realms.Clear();
            if (CanBrowse) ResetDomains();
        }
        var choices = frame.Groups.Where(g => g.Key > 0).OrderBy(g => g.Key)
            .Select(g => new TargetGroup(g.Key, g.Value)).ToArray();
        if (!TargetGroups.SequenceEqual(choices))
        {
            var item = ItemGroup;
            var announcement = AnnouncementGroup;
            Invalidate();
            TargetGroups = choices;
            ItemGroup = choices.FirstOrDefault(g => g == item);
            AnnouncementGroup = choices.FirstOrDefault(g => g == announcement);
        }
        UpdateServiceActions(frame);
        if (monitoring)
        {
            var groups = management?.AllowedServiceGroups == null ? "*" : string.Join(",", management.AllowedServiceGroups);
            var view = string.Join(",", frame.Groups.Keys.Where(g => CanSee(session, g)).Order());
            Output.Observe(frame, Services.AllServices, $"{groups}/{view}/{CanReadServices}/{session.Permissions.Contains("agents.read")}");
        }
        else if (TerminalAvailable) Output.Reset();
        if (Page == TerminalPage && monitoring) Output.RefreshMonitor(session, frame);
        else Output.CloseMonitor();
        TerminalAvailable = monitoring;
        BindHistory(session);
        if (Page != TerminalPage)
        {
            Notifications.Center.Update(frame, monitoring, monitoring && CanReadServices, CanReadGame, Services.AllServices);
            Notifications.Center.UpdateChannels(Realms);
        }
        if (!monitoring) Notifications.ShowingConnection = false;
        if (!monitoring && Services.Inspecting) Services.CloseDetailCommand.Execute(null);
        LastSeen = $"Poslední snímek  {frame.CapturedAt.ToLocalTime():HH:mm:ss}";
        CanSearch = session.Permissions.Contains("items.search");
        CanAnnounce = CanReadGame && session.Permissions.Contains("announcements.send");
        CanBroadcast = CanAnnounce && session.Permissions.Contains("announcements.send.all");
        if (!CanSearch) { ItemGroup = null; Matches = []; }
        if (!CanAnnounce) { AnnouncementGroup = null; Text = ""; Invalidate(); }
        if (!CanBroadcast) AllGroups = false;
        if (Page == 1 && !CanSearch || Page == 2 && !CanAnnounce || Page == 3 && !CanRead) Page = 0;
        if (!monitoring && Page == 0) Page = 4;
        bool hadBack = CanGoBack, hadForward = CanGoForward;
        _history.Prune(route => Valid(route, frame));
        if (hadBack != CanGoBack || hadForward != CanGoForward) Home.Refresh();
        if (!context.DataIsFresh)
        {
            Live = false;
            Invalidate();
            await PollServices(session, frame);
            return;
        }
        if (!Live || changed)
        {
            _refreshPending = true;
            Invalidate();
            Live = true;
        }
        if (_plan?.ExpiresUtc <= DateTimeOffset.UtcNow)
        {
            Invalidate();
            Message = "Platnost náhledu skončila. Vytvořte nový náhled.";
        }
        await PollServices(session, frame);
        if (_session != session || session.Generation != frame.Generation) return;
        if (_refreshPending && !Busy && CanReadGame)
        {
            _refreshPending = false;
            foreach (var row in History.Where(r => r.Pending && !r.ServiceAction).ToArray())
                await Run(async s => Record(s, await s.GetGameOperationAsync(row.Id, _stop.Token)));
        }
    }

    private async Task Run(Func<IGameAdminSession, Task> action)
    {
        if (Busy || !Live || _session?.LiveSnapshot == null || _session.ReadMonitoring().Source != MonitoringSource.Live) return;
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
                _ => ReasonText(ex.Code)
            };
        }
        catch { Message = "Odpověď se nepodařilo potvrdit. Stav zápisu ověřte v operacích."; }
        finally { Busy = false; }
    }

    private string ServiceName(uint id) => _session?.ReadMonitoring().Services.GetValueOrDefault(id)?.Name ?? $"Služba #{id}";
    private byte? AnnouncementTargetId => AnnouncementGroup != null && TargetGroups.Contains(AnnouncementGroup)
        ? AnnouncementGroup.Id : null;

    [RelayCommand]
    private Task Find() => Run(async s =>
    {
        if (!CanSearch || ItemGroup is not { Id: var groupId } target || !TargetGroups.Contains(target) ||
            !ushort.TryParse(string.IsNullOrWhiteSpace(ItemId) ? "0" : ItemId, out var item) ||
            item == 0 && string.IsNullOrWhiteSpace(ItemName))
        {
            Message = "Vyberte skupinu a ID nebo název předmětu.";
            return;
        }
        Matches = [];
        ResultHint = "";
        var generation = s.Generation;
        var result = await s.FindItemsAsync(new(Guid.NewGuid(), groupId, item, ItemName), _stop.Token);
        if (s != _session || !_context.IsCurrent(_session!) || generation != s.Generation || !CanSearch || target != ItemGroup) return;
        ResultHint = "Ve zvolené skupině nebyly nalezeny žádné předměty.";
        Matches = result.Worlds.SelectMany(w => w.Items.Length > 0
            ? w.Items.Select(i => new ItemRow(ServiceName(w.ServiceId), i.ItemId.ToString(),
                string.IsNullOrWhiteSpace(i.Name) ? "Bez názvu" : i.Name, $"Kód {i.InitialState}"))
            : new[] { new ItemRow(ServiceName(w.ServiceId), "—", w.Outcome switch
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
        if (!CanAnnounce || AllGroups && !CanBroadcast || !AllGroups && AnnouncementTargetId == null ||
            string.IsNullOrWhiteSpace(Text) || Text.Length > 1024 || Text.Any(c => c > 255 || char.IsControl(c)))
        {
            Message = "Zvolte cíl a zadejte zprávu s nejvýše 1 024 znaky Latin-1.";
            return;
        }
        var generation = s.Generation;
        var query = new PreviewAnnouncementQuery(Guid.NewGuid(), AllGroups ? null : AnnouncementTargetId, AllGroups, Text);
        var plan = await s.PreviewAnnouncementAsync(query, _stop.Token);
        if (_session != s || !CanAnnounce || !Live || !_context.IsCurrent(_session!) || generation != s.Generation || query.Text != Text ||
            query.AllGroups != AllGroups || !AllGroups && query.GroupId != AnnouncementTargetId) return;
        if (!AllGroups && plan.Targets.Any(t => t.GroupId != query.GroupId))
        {
            Message = "Cíle náhledu neodpovídají vybrané skupině.";
            return;
        }
        _plan = plan;
        PreviewText = plan.Text;
        Recipients = plan.Targets.Select(Label).ToArray();
        RecipientSummary = $"Dostupné cíle  {plan.Targets.Count(t => t.ServiceId.HasValue)} z {plan.Targets.Length}";
        ValidUntil = $"Platí do {plan.ExpiresUtc.ToLocalTime():HH:mm:ss}";
        Ready = plan.Targets.Any(t => t.ServiceId.HasValue);
    });

    private string Label(AnnouncementTarget t)
    {
        var group = TargetGroups.FirstOrDefault(g => g.Id == t.GroupId)?.ToString() ?? $"Skupina #{t.GroupId}";
        return group + "   ·   " + (t.ServiceId is { } id ? ServiceName(id) : "Cíl nedostupný");
    }

    private void Record(IGameAdminSession owner, GameOperation result)
    {
        if (_session != owner || !CanReadGame || !owner.Permissions.Contains("game.operations.read.own")) return;
        NotifyResult(NotificationKind.Announcement, result.OperationId, result.State, "Odeslání oznámení hráčům");
        var old = History.FirstOrDefault(h => !h.ServiceAction && h.Id == result.OperationId);
        if (old != null) History.Remove(old);
        History.Insert(0, new(result.OperationId, result.State,
            (result.ReasonCode == null ? "" : result.ReasonCode + "\n") +
            string.Join("\n", result.Deliveries.Select(d => $"{Label(d.Target)}    ·    {HistoryRow.Describe(d.Outcome)}")),
            result.State == "Accepted"));
    }

    [RelayCommand]
    private Task Confirm() => Run(async s =>
    {
        if (!CanAnnounce || !s.Permissions.Contains("announcements.send") ||
            !s.Permissions.Contains("game.operations.read.own") || AllGroups && !s.Permissions.Contains("announcements.send.all") ||
            !Ready || _plan is not { } plan || plan.ExpiresUtc <= DateTimeOffset.UtcNow ||
            !_context.IsCurrent(_session!)) { Invalidate(); return; }
        Invalidate();
        var id = Guid.NewGuid();
        OperationId = id.ToString();
        History.Insert(0, new(id, "Čeká na výsledek", "", true));
        ShowTab("game");
        Notifications.Center.Track(NotificationKind.Announcement, id);
        try { Record(s, await s.SendAnnouncementAsync(new(Guid.NewGuid(), id, plan.PreviewId), _stop.Token)); }
        catch (Exception ex)
        {
            if (_session == s)
                NotifyResult(NotificationKind.Announcement, id,
                    ex is ControlException { Code: "Forbidden" or "InvalidRequest" or "PreviewExpired" } ? "Rejected" : "Unverified",
                    "Odeslání oznámení hráčům");
            throw;
        }
    });

    [RelayCommand]
    private Task Inspect() => Run(async s =>
    {
        AnnouncementFocus = null;
        if (CanReadGame && Guid.TryParse(OperationId, out var id)) Record(s, await s.GetGameOperationAsync(id, _stop.Token));
        else Message = "Zadejte platný identifikátor operace.";
    });

    [RelayCommand]
    private async Task Logout()
    {
        if (_session is not { } session) return;
        _session = null;
        Realms.Clear();
        ResetDomains();
        _context = default;
        Agents.Synchronize(null, default, false);
        Security.Attach(null);
        Connection = new();
        OnPropertyChanged(nameof(Connection));
        Notifications.Reset();
        AnnouncementFocus = null;
        Services.PropertyChanged -= SelectionChanged;
        Output.PropertyChanged -= SelectionChanged;
        Output.Reset();
        ResetManagement();
        TerminalAvailable = SignedIn = Live = false;
        Page = 0;
        History.Clear();
        Services.Clear();
        Matches = [];
        ItemGroup = AnnouncementGroup = null;
        TargetGroups = [];
        Message = ItemId = ItemName = Text = OperationId = LastSeen = "";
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
