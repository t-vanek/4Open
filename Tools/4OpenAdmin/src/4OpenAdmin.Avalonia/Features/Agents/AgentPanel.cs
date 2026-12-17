using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed record ProbeRow(AgentProbeItem Item)
{
    public string Time => Item.FinishedUtc?.ToLocalTime().ToString("dd.MM.yyyy   HH:mm:ss")
        ?? (Item.Status == "Queued" ? $"Do {Item.StartByUtc.ToLocalTime():HH:mm:ss}" : "Čeká na výsledek");
    public string Operation => Item.OperationId.ToString("D");
    public string Step => Item.StepId.ToString("D");
    public bool Pending => Item.Status is "Queued" or "Issued";
    public bool Healthy => Item.Status == "Observed" && Item.Observation == "Running";
    public string Result => Item.Status switch
    {
        "Observed" when Item.Observation == "Running" => "Běžel",
        "Observed" when Item.Observation == "Stopped" => "Byl zastaven",
        "Queued" => "Čeká ve frontě",
        "Issued" => "Ověřuje se",
        "Unavailable" => "Bez měření",
        "Expired" => "Vypršela lhůta",
        "BindingChanged" => "Změna přístupu",
        "JournalChanged" => "Změna deníku",
        "Conflict" => "Neshoda údajů",
        _ => "Nejistý výsledek"
    };
    public string Note => Item.Status switch
    {
        "Observed" => "Agent ověřil stav procesu Patch.",
        "Queued" => "Čeká na hlášení agenta.",
        "Issued" => "Čekáme na výsledek z deníku.",
        "Unavailable" => "Ověřte spojení agenta s místní službou observer.",
        "Expired" => "Zkontrolujte spojení a čas na obou strojích.",
        "BindingChanged" => "Ověřte schválení instance na serveru.",
        "JournalChanged" => "Prověřte původní deník v instanci.",
        "Conflict" => "Porovnejte ID kroku a záznamy obou stran.",
        _ => "V deníku chybí potvrzený výsledek."
    };
}

public sealed record InstanceServiceRow(InstanceService Service, string Scope, string Monitoring)
{
    public string Label => Service.Name;
    public string Number => $"{Service.Kind} · {Service.ServerId}";
    public string Identity => Service.Id.ToString("D");
    public bool Running => Monitoring == "Běží";
    public bool Interrupted => Service.Measurement?.Channel is ControlChannelState.Disconnected or ControlChannelState.Stale;
    public string Channel => Service.Measurement?.Channel switch
    {
        ControlChannelState.Current => "Odpovídá",
        ControlChannelState.Disconnected => "Odpojeno",
        ControlChannelState.Waiting => "Čeká na data",
        ControlChannelState.Stale => "Bez odezvy",
        _ => "Nenastaveno"
    };
    public bool Missing => Service.Measurement?.Registration == MapLinkState.Missing;
    public string Registration => Service.Kind != InstanceServiceKind.Map ? "" : Service.Measurement?.Registration switch
    {
        MapLinkState.Registered => $"Registrována · hráčů {Service.Measurement.RegisteredPlayers}",
        MapLinkState.Missing => "Ve Worldu chybí",
        _ => "Registrace neověřena"
    };
}

public sealed partial class AgentPanel : ObservableObject
{
    private IDesktopAdminSession? _session;
    private SessionContext _context;
    private CancellationTokenSource? _active;
    private AgentDiagnosticsPage? _page;
    private Guid? _tracking, _filter;
    private long _refreshAt;
    private int _missing;
    [ObservableProperty] private bool canSearch;
    [ObservableProperty] private bool supported, online, busy, canRequest, canProbe, connected, searching;
    [ObservableProperty] private string name = "Instance Patch", version = "", lastReport = "—", link = "Ověřuji";
    [ObservableProperty] private string process = "—", journal = "—", hint = "", message = "", lookup = "";
    [ObservableProperty] private ProbeRow[] rows = [];
    [ObservableProperty] private bool showingInventory;
    [ObservableProperty] private InstanceServiceRow[] inventory = [];
    [ObservableProperty] private string inventoryTitle = "";

    [RelayCommand]
    private void ToggleInventory()
    {
        if (Inventory.Length == 0) return;
        ShowingInventory = !ShowingInventory;
        if (ShowingInventory) _refreshAt = 0;
    }

    private void ClearInventory()
    {
        Inventory = [];
        InventoryTitle = "";
        ShowingInventory = false;
    }

    private void ShowInventory(AgentDiagnosticsPage page)
    {
        if (page.Instance is not { Services.Length: > 0 } instance)
        {
            ClearInventory();
            return;
        }
        var services = instance.Services;
        var worlds = services.Where(s => s.Kind == InstanceServiceKind.World).ToDictionary(s => s.Id);
        var rows = services.Select(s =>
        {
            var scope = s.Group == 0 ? "Společná služba" : $"Skupina {s.Group}";
            if (s.WorldId is Guid id && worlds.TryGetValue(id, out var world)) scope += $"  ›  {world.Name}";
            var status = s.Measurement switch
            {
                null => s.MonitoringSupported && s.Kind == InstanceServiceKind.Patch
                    ? Connected ? Process : "Neověřeno" : "Pouze registrace",
                { Observation: { Link: AgentLink.Delayed } } => "Zpoždění",
                { Observation: not { Link: AgentLink.Live } } => "Neověřeno",
                { Observation.SupportsReading: false } => "Starší agent",
                { Observation.Process: AgentProcess.Running } => "Běží",
                { Observation.Process: AgentProcess.Stopped } => "Zastaven",
                _ => "Bez měření"
            };
            return new InstanceServiceRow(s, scope, status);
        }).ToArray();
        if (Inventory.Length == 0 && rows.Length > 1 && !Searching && _tracking == null) ShowingInventory = true;
        // Keep scroll position when a heartbeat changes only the sample timestamp.
        if (Inventory.Length != rows.Length || Inventory.Zip(rows).Any(p =>
            p.First.Identity != p.Second.Identity || p.First.Label != p.Second.Label || p.First.Scope != p.Second.Scope ||
            p.First.Monitoring != p.Second.Monitoring || p.First.Channel != p.Second.Channel ||
            p.First.Registration != p.Second.Registration)) Inventory = rows;
        InventoryTitle = $"Služby instance · {rows.Length}";
    }

    private Action<TerminalProbe>? _terminalResult;

    internal bool PatchCheckPending => Busy || _tracking != null || _terminalResult != null;

    internal async Task CheckPatch(IDesktopAdminSession session, SessionContext context, Guid expectedNode,
        Func<bool> current, Action<TerminalProbe> result)
    {
        if (PatchCheckPending)
        {
            result(new(null, "ERROR", "Patch check in progress. Wait for the result."));
            return;
        }
        _terminalResult = result;
        Synchronize(session, context, false, refresh: false);
        var source = _active;
        if (source != null) await Refresh();
        if (_terminalResult != result) return;
        if (!current() || source == null || !Current(source) || !CanProbe || !session.Permissions.Contains("agents.probe") ||
            _page?.Node.NodeId != expectedNode)
        {
            _terminalResult = null;
            result(new(null, "ERROR", _page?.Pending == true ? "Another Patch check is pending." :
                "Patch check unavailable. Check instance, permissions and agent journal."));
            return;
        }
        await Probe();
    }

    internal void Synchronize(IDesktopAdminSession? session, SessionContext context, bool selected, bool refresh = true)
    {
        var supported = session is IAgentDiagnostics { SupportsAgentDiagnostics: true } &&
            session.Permissions.Contains("agents.read") && session.Permissions.Contains("services.read") &&
            (session is not IServiceManagement manager || manager.AllowsServiceGroup(0));
        if (session != _session || !supported) _terminalResult = null;
        var active = (selected || _terminalResult != null) && supported && context.DataIsFresh;
        if (_session != session || context != _context || Supported != supported || active != (_active != null))
        {
            _active?.Cancel();
            _active?.Dispose();
            _active = null;
            if (_session != session || !supported)
            {
                _tracking = _filter = null;
                Searching = false;
                Lookup = "";
            }
            _session = session;
            _context = context;
            Supported = supported;
            Online = active;
            CanSearch = Busy = false;
            _page = null;
            Rows = [];
            ClearInventory();
            Connected = CanProbe = false;
            Name = "Instance Patch";
            Version = Message = "";
            Process = Journal = LastReport = "—";
            Link = active ? "Ověřuji" : "Bez spojení";
            Hint = active ? "Načítám stav instance…" : "Po obnovení spojení s Orchestratorem se stav načte znovu.";
            if (active) _active = new();
            _refreshAt = 0;
        }
        CanRequest = supported && session!.Permissions.Contains("agents.probe");
        if (refresh && active && !Busy && Environment.TickCount64 >= _refreshAt) _ = Refresh();
    }

    private bool Current(CancellationTokenSource source) =>
        _active == source && _session != null && _context.IsCurrent(_session);

    [RelayCommand]
    private Task Refresh() => Load(false);

    [RelayCommand]
    private Task Probe() => Load(true);

    [RelayCommand]
    private async Task Search()
    {
        if (!CanSearch) return;
        if (!Guid.TryParse(Lookup.Trim(), out var id) || id == Guid.Empty)
        {
            Message = "Zadejte celé ID kontroly.";
            return;
        }
        _filter = id;
        await Refresh();
    }

    [RelayCommand]
    private async Task ToggleSearch()
    {
        if (!CanSearch) return;
        Searching = !Searching;
        if (Searching) return;
        Lookup = "";
        _filter = null;
        await Refresh();
    }

    private async Task Load(bool submit)
    {
        if (Busy || _active is not { } source || !Current(source) || _session is not IAgentDiagnostics api) return;
        if (submit && (!CanRequest || !CanProbe || _page == null)) return;
        Busy = true;
        CanSearch = CanProbe = false;
        var sending = submit;
        var tracking = _tracking;
        string? failure = null;
        try
        {
            if (submit)
            {
                ShowingInventory = false;
                _filter = null;
                Searching = false;
                Lookup = "";
                var request = new AgentProbeRequest(Guid.NewGuid(), Guid.NewGuid(), _page!.Node.NodeId, _page.BindingRevision);
                _missing = 0;
                tracking = _tracking = request.OperationId;
                _terminalResult?.Invoke(new(tracking, "PROBE", "Checking Patch process."));
                Message = "Odesílám žádost o kontrolu Patch…";
                var accepted = await api.RequestAgentProbeAsync(request, source.Token);
                if (!Current(source)) return;
                sending = false;
                if (accepted.OperationId != request.OperationId) throw new InvalidDataException();
            }
            var query = new AgentDiagnosticsQuery(Guid.NewGuid(), _filter ?? _tracking);
            var page = await api.GetAgentDiagnosticsAsync(query, source.Token);
            if (!Current(source)) return;
            if (page.Match != null && page.Match.OperationId != query.OperationId ||
                page.Instance is { } inventory && inventory.InstanceId != page.Node.NodeId)
                throw new InvalidDataException("Mismatched instance.");
            _page = page;
            Show(page);
        }
        catch (Exception ex)
        {
            if (!Current(source)) return;
            var code = failure = (ex as ControlException)?.Code;
            if (sending && code is "Busy" or "AgentUnavailable" or "JournalChanged" or "Forbidden" or "TargetChanged" or "OperationConflict")
                _tracking = null;
            Message = code switch
            {
                "Busy" => "V instanci už probíhá kontrola. Vyčkejte na výsledek.",
                "AgentUnavailable" => "Agent nebo jeho deník není dostupný.",
                "JournalChanged" => "Deník se změnil. Ověřte původní záznamy v instanci.",
                "Forbidden" => "Pro tuto akci nemáte oprávnění.",
                "TargetChanged" or "OperationConflict" => "Změnilo se schválení instance. Obnovte přehled.",
                _ when _tracking.HasValue => "Ověřuji přijetí podle ID. Požadavek se nebude opakovat.",
                _ => "Stav instance nelze načíst. Zkontrolujte spojení s Orchestratorem."
            };
            ClearInventory();
            if (code == "Forbidden") Rows = [];
            _page = null;
            Connected = false;
            Link = "Neověřeno";
            Process = Journal = "—";
            Hint = "";
        }
        finally
        {
            if (_active == source)
            {
                Busy = false;
                CanSearch = _tracking == null;
                if (tracking is Guid id && _terminalResult is { } result)
                {
                    if (_tracking == null)
                    {
                        _terminalResult = null;
                        var item = _page?.Match ?? _page?.History.FirstOrDefault(x => x.OperationId == id);
                        if (item != null)
                        {
                            result(TerminalProbe.From(item));
                        }
                        else result(new(id, "PROBE_ERROR", failure ?? "Result unavailable. Check the agent journal by ID."));
                    }
                    else if (submit) result(new(id, "PROBE_WAIT", sending ? "No reply. Checking by ID without resubmitting." :
                        "Waiting for agent."));
                }
                _refreshAt = Environment.TickCount64 + (ShowingInventory || _tracking != null || _page?.Pending == true ? 2000 : 10000);
            }
        }
    }

    internal static string DescribeLink(AgentLink link) => link switch
    {
        AgentLink.Live => "Připojen", AgentLink.Delayed => "Zpoždění", AgentLink.Revoked => "Neschválen",
        AgentLink.Offline => "Odpojen", AgentLink.Synchronizing => "Připojuje se", _ => "Neověřeno"
    };

    private void Show(AgentDiagnosticsPage page)
    {
        var node = page.Node;
        Name = node.NodeName;
        Version = page.Version is { } v ? $"4OpenAgent {v}" : "4OpenAgent";
        Connected = node.Link == AgentLink.Live;
        Link = DescribeLink(node.Link);
        LastReport = node.LastReportUtc?.ToLocalTime().ToString("dd.MM.   HH:mm:ss") ?? "Dosud žádné";
        Process = node.Process switch { AgentProcess.Running => "Běží", AgentProcess.Stopped => "Zastaven", _ => "Neověřeno" };
        ShowInventory(page);
        Journal = page.Journal switch
        {
            AgentJournalStatus.Readable => "Čitelný", AgentJournalStatus.Disabled => "Vypnutý",
            AgentJournalStatus.Unavailable => "Nedostupný", AgentJournalStatus.Changed => "Vyměněný",
            AgentJournalStatus.Advertised => "Bez ověření", _ => "Neověřeno"
        };
        Hint = node.Link switch
        {
            AgentLink.Offline => "Zkontrolujte, zda agent běží a má spojení s Orchestratorem.",
            AgentLink.Delayed => "Hlášení má zpoždění. Vyčkejte na nový stav instance.",
            AgentLink.Synchronizing => "Čekáme na první hlášení agenta.",
            AgentLink.Revoked => "Správce musí ověřit certifikát a schválit instanci v Orchestratoru.",
            AgentLink.Unverified => "Ověřte dostupnost registru schválených instancí.",
            _ => page.Journal switch
            {
                AgentJournalStatus.Changed => "Deník se změnil. Prověřte původní záznamy a schválení instance.",
                AgentJournalStatus.Disabled => "Nastavte v instanci trvalý adresář pro deník a restartujte agenta.",
                AgentJournalStatus.Unavailable => "Ověřte připojení úložiště deníku a přístupová práva agenta.",
                AgentJournalStatus.Advertised => "Starší agent hlásí deník bez ověření čitelnosti.",
                AgentJournalStatus.Readable when !CanRequest => "Máte přístup pouze ke čtení.",
                AgentJournalStatus.Readable => "Kontrola přečte stav procesu Patch a uloží výsledek do deníku.",
                _ => "Zkontrolujte registr a schválení agenta."
            }
        };
        Message = page.Pending ? "Probíhá kontrola Patch. Výsledek se načte automaticky." : "";
        var rows = _filter.HasValue ? (page.Match == null ? [] : new[] { page.Match }) : page.History;
        if (_filter.HasValue && page.Match == null) Message = "V této instanci není kontrola s uvedeným ID.";
        if (!_filter.HasValue && _tracking is Guid id)
        {
            var match = page.Match ?? rows.FirstOrDefault(x => x.OperationId == id);
            if (match == null)
            {
                // Three completed lookups without a record. Retain the ID for manual reconciliation.
                if (++_missing >= 3)
                {
                    _tracking = null;
                    _filter = id;
                    Searching = true;
                    Lookup = id.ToString("D");
                    rows = [];
                    Message = "Server přijetí nepotvrdil. Uložte si ID a ověřte jej později.";
                }
                else Message = $"Čekám na potvrzení kontroly {id:D}.";
            }
            else if (match.Status is "Queued" or "Issued") _missing = 0;
            else
            {
                Message = "Kontrola Patch   ·   " + new ProbeRow(match).Result;
                _tracking = null;
            }
        }
        if (!Rows.Select(r => r.Item).SequenceEqual(rows)) Rows = rows.Select(r => new ProbeRow(r)).ToArray();
        CanProbe = CanRequest && Connected && !page.Pending && _tracking == null &&
            page.Journal is AgentJournalStatus.Readable or AgentJournalStatus.Advertised;
    }
}
