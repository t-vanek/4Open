using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed partial class ReviewRow(string service, string process, string restart, bool stopping) : ObservableObject
{
    public string Service { get; } = service;
    public string Process { get; } = process;
    public string Restart { get; } = restart;
    public bool Stopping { get; } = stopping;
    public string Effect { get; init; } = "";
    [ObservableProperty] private string players = "", measured = "", activity = "";

    internal void Update(ServiceActionTarget target)
    {
        Players = OperationImpact.Count(target)?.ToString() ?? "—";
        Activity = target.Activity switch
        {
            ServiceActivity.Connections => $"Aktivní spojení   ·   {Players}",
            ServiceActivity.LogEvents => "",
            _ => $"Hráči online   ·   {Players}"
        };
        Measured = target.MeasuredAtUtc?.ToLocalTime().ToString("HH:mm:ss") ?? "";
    }
}

public sealed partial class Workspace
{
    [ObservableProperty] private string autoState = "", actionNotice = "";
    [ObservableProperty] private bool repairRestart, showRestartOption;
    [ObservableProperty] private bool suggestReconnect;
    [ObservableProperty] private bool canReadGame, canReadServices, showActions;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PanelOpen)), NotifyPropertyChangedFor(nameof(ShowingReview))]
    private bool reviewing;
    [ObservableProperty] private bool canStart, canStop, canReconnect, canRestart, canAuto;
    [ObservableProperty] private bool dockerStop, dockerRestart;
    [ObservableProperty] private bool canManageAutomation;
    [ObservableProperty] private string recoveryLabel = "", maintenanceLabel = "";
    [ObservableProperty] private string startHint = "", stopHint = "", reconnectHint = "", restartHint = "", autoHint = "";
    [ObservableProperty] private string autoLabel = "", restartLabel = "", reviewTitle = "", reviewWarning = "",
        reviewSummary = "", reviewExpiry = "", confirmLabel = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PrimaryImpact)), NotifyPropertyChangedFor(nameof(OtherImpacts)), NotifyPropertyChangedFor(nameof(HasAffectedMaps))]
    private ReviewRow[] reviewRows = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PrimaryImpact)), NotifyPropertyChangedFor(nameof(OtherImpacts)), NotifyPropertyChangedFor(nameof(HasAffectedMaps))]
    private bool remoteInterruption;
    public ReviewRow? PrimaryImpact => RemoteInterruption ? ReviewRows.FirstOrDefault() : null;
    public bool HasAffectedMaps => RemoteInterruption && ReviewRows.Length > 1;
    public ReviewRow[] OtherImpacts => HasAffectedMaps ? ReviewRows[1..] : [];
    [ObservableProperty] private bool destructive;
    [ObservableProperty] private bool impactChanged;
    [ObservableProperty] private string impactHeading = "Hráči", reviewPolicyHeading = "Restart";
    private ServiceActionTarget[] _displayTargets = [];
    private ServiceActionPlan? _review;
    private long _reviewGeneration;
    private long _selectionRevision;

    // The command target is independent of the log filter and service list selection.
    public ServiceRowViewModel? ActionTarget => Page == 8
        ? Output.Selected is { } item && item.Target == item.Row.Target ? item.Row : null
        : Services.Selected;

    private void SelectionChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender == Services && args.PropertyName == nameof(Services.Selected))
        {
            UpdateMapChannels();
            if (Page == 8) return;
        }
        else if (sender != Output || args.PropertyName != nameof(Output.Selected) || Page != 8) return;
        ActionTargetChanged();
    }

    partial void OnPageChanged(int oldValue, int newValue)
    {
        if (oldValue == 8 || newValue == 8) ActionTargetChanged();
    }

    private void ActionTargetChanged()
    {
        OnPropertyChanged(nameof(ActionTarget));
        ProgressOpen = false;
        ManagingService = ChoosingService = false;
        _selectionRevision++;
        if (_review is { ServiceId: not 0 }) CancelService();
        if (_session != null) UpdateServiceActions(_session.ReadMonitoring());
    }

    private string ActionReason(IDesktopAdminSession session, MonitoringFrame frame, Service? selected,
        string permission, string? action = null)
    {
        var management = session as IServiceManagement;
        var binding = selected == null ? null : ServiceBinding.Resolve(selected);
        if (management?.SupportsServicePlans != true)
            return binding?.Source == ProcessSource.Agent ? "V této relaci je povolený pouze dohled." :
                "Pro ovládání služeb aktualizujte Orchestrator.";
        if (frame.Source != MonitoringSource.Live) return "Čekáme na aktuální data Orchestratoru.";
        if (!CanReadServices || !session.Permissions.Contains("services.read") || !session.Permissions.Contains(permission))
            return "Chybí oprávnění.";
        if (permission == "services.autostart.write")
            return management.AllowsServiceGroup(null) ? "" : "AutoStart vyžaduje oprávnění pro celé prostředí.";
        if (binding?.Source == ProcessSource.Agent && (binding.Driver != ServiceDriver.Agent ||
            management.ControlTarget?.NodeId != binding.NodeId || !session.Permissions.Contains("agents.control") ||
            !session.Permissions.Contains("agents.read") ||
            frame.AgentFor(selected!) is not { Link: AgentLink.Live } report ||
            report.RegisteredId != binding.RegisteredId || report.ControllableIdentity != binding.ProcessIdentity))
            return "Chybí ověřený stav procesu nebo oprávnění k zásahu přes agenta.";
        if (selected != null && !management.AllowsServiceGroup(selected.GroupId)) return "Tuto skupinu můžete pouze sledovat.";
        if (action == null) return "";
        if (binding?.Supports(action) != true) return "Orchestrator tento zásah nepodporuje.";
        if (action == "Start" && !(selected is { StatusCode: 1 } && (selected.LinkState == "Disconnected" ||
            binding.Driver == ServiceDriver.Agent && selected.LinkState == "NotConfigured"))) return "Spustit lze jen zastavený proces.";
        if (action == "Stop" && selected?.StatusCode != 4) return "Zastavit lze jen běžící proces.";
        return "";
    }

    private void UpdateServiceActions(MonitoringFrame frame)
    {
        if (_session is not { } session) return;
        var management = session as IServiceManagement;
        bool supported = management?.SupportsServicePlans == true;
        CanReadServices = supported && session.Permissions.Contains("operations.read.own") &&
            session.Permissions.Contains("services.read") && (management?.ControlTarget == null || session.Permissions.Contains("agents.read"));
        if (!CanReadServices ||
            _progressTarget is { } original && (management?.AllowsServiceGroup(original.Group) == false || !CanSee(session, original.Group)) ||
            !ProgressOpen && _hideSubmission != 0 && Environment.TickCount64 >= _hideSubmission) ClearSubmission();
        var selected = frame.Services.GetValueOrDefault(ActionTarget?.Id ?? 0);
        var binding = selected == null ? null : ServiceBinding.Resolve(selected);
        ShowActions = selected != null;
        bool outsideGroup = selected != null && management?.AllowsServiceGroup(selected.GroupId) == false;
        bool remote = binding?.Driver == ServiceDriver.Agent;
        bool container = remote || binding?.Driver == ServiceDriver.Docker;
        bool dockerOnly = frame.Services.Count > 0 && frame.Services.Values.All(s =>
            ServiceBinding.Resolve(s).Source is ProcessSource.Docker or ProcessSource.Agent);
        string Managed(string action, string permission) => ActionReason(session, frame, selected, permission, action);
        StartHint = Managed("Start", "services.start");
        StopHint = Managed("Stop", "services.stop");
        ReconnectHint = Managed("Reconnect", "services.reconnect") is { Length: > 0 } c ? c :
            selected is { LinkState: "Connected", LinkGeneration: > 0 } ? "" : "Chybí ověřené spojení.";
        RestartHint = Managed("RestartPolicy", "services.restart-policy.write") is { Length: > 0 } d ? d :
            selected?.RestartEnabled == null ? "Nastavení restartu není známé." : "";
        AutoHint = dockerOnly ? "Spouštění kontejnerů řídí Docker." : ActionReason(session, frame, selected, "services.autostart.write");
        CanStart = StartHint == "";
        CanManageAutomation = remote && selected?.Automation != null &&
            Managed("Recovery", "agents.automation") == "" && Managed("Maintenance", "services.start") == "";
        RecoveryLabel = selected?.Automation?.Recovery == true ? "Vypnout obnovu…" : "Zapnout obnovu…";
        MaintenanceLabel = selected?.Automation?.Maintenance == true ? "Ukončit údržbu…" : "Zahájit údržbu…";
        CanStop = StopHint == "";
        DockerStop = container && CanStop;
        DockerRestart = DockerStop && Managed("Restart", "services.start") == "";
        CanReconnect = ReconnectHint == "";
        CanRestart = RestartHint == "";
        CanAuto = AutoHint == "";
        AutoState = dockerOnly ? "Řídí Docker" : frame.AutoStart.Enabled ? "Zapnutý" : "Vypnutý";
        RepairRestart = CanRestart && selected?.RestartPersisted == false;
        ShowRestartOption = CanRestart && !RepairRestart;
        SuggestReconnect = CanReconnect && ActionTarget?.Health.Response == ServiceResponse.Timeout;
        ActionNotice = frame.Source != MonitoringSource.Live ? "Zásahy vyžadují aktuální snímek." :
            selected?.Automation is { } rule && frame.AgentFor(selected)?.Link == AgentLink.Live ?
                $"{selected.HostLabel}   ·   {AutomationText.Describe(rule)}" :
            remote && (CanStart || DockerStop) ? $"4OpenAgent   ·   {selected!.HostLabel}" :
            binding?.Source == ProcessSource.Agent ? "4OpenAgent · pouze sledování" :
            container && selected!.StatusCode == uint.MaxValue ? "Stav kontejneru nelze ověřit. Zkontrolujte pomocnou službu Dockeru." :
            container && (DockerStop || CanStart) ? $"Docker   ·   {selected!.HostLabel}" :
            CanStart || CanReconnect || RepairRestart || ShowRestartOption || CanStop && !container ? "" :
            outsideGroup || !supported || !CanReadServices || !session.Permissions.Any(x => x is "services.start" or "services.stop" or
                "services.reconnect" or "services.restart-policy.write") ? "Pouze čtení" : "V tomto stavu není k dispozici žádný zásah.";
        AutoLabel = frame.AutoStart.Enabled ? "Vypnout AutoStart" : "Zapnout AutoStart";
        RestartLabel = selected?.RestartPersisted == false ? "Opravit uložení restartu" : selected?.RestartEnabled switch
        {
            true => "Zakázat restart", false => "Povolit restart", _ => "Automatický restart"
        };

        UpdateServicePanel(frame, selected, supported && CanReadServices && !outsideGroup &&
            session.Permissions.Any(x => x is "services.start" or "services.stop" or "services.reconnect" or "services.restart-policy.write"));

        if (_review is not { } plan) return;
        if (TerminalCode != null && _terminalRevision != Output.SessionRevision)
        {
            CancelService();
            return;
        }
        if (TerminalCode != null) Output.Countdown = $"{Math.Max(0, Math.Ceiling((plan.ExpiresUtc - frame.ServerNow).TotalSeconds))}s";
        bool expired = plan.ServiceId != 0 && plan.ExpiresUtc <= frame.ServerNow;
        if (!Valid(frame, plan, allowExpired: expired))
        {
            if (TerminalCode != null) Output.Answer("Preview invalidated. Service state or permissions changed. No action sent.", "CANCEL");
            else Message = "Náhled už není aktuální. Zkontrolujte cíl a vytvořte nový náhled.";
            CancelService();
        }
        else if (expired)
        {
            ReviewExpired = ImpactChanged = true;
            Reviewing = false;
            ReviewExpiry = "Platnost náhledu vypršela";
            ReviewSummary = "Před potvrzením znovu načtěte stav služby a dopad zásahu.";
            ReviewRows = [];
        }
        else if (!ReviewExpired)
        {
            if (Destructive) UpdateImpact(frame, plan);
            if (!ImpactChanged) ReviewExpiry = $"Platí ještě {Math.Ceiling((plan.ExpiresUtc - frame.ServerNow).TotalSeconds)} s";
        }
        if (TerminalCode != null && (ReviewExpired || ImpactChanged))
        {
            Output.Answer((ReviewExpired ? "Preview expired." : "Impact changed. Preview cancelled.") +
                " No action sent. Run the command again.", "CANCEL");
            CancelService();
        }
    }

    private void UpdateImpact(MonitoringFrame frame, ServiceActionPlan plan)
    {
        var latest = _displayTargets.Select(t => OperationImpactEvaluator.Latest(frame, t)).ToArray();
        if (latest.SequenceEqual(_displayTargets)) return;
        for (int i = 0; i < latest.Length; i++)
        {
            var current = latest[i];
            if (!OperationImpact.RequiresNewPreview(plan.Action, OperationImpact.Count(_displayTargets[i]), OperationImpact.Count(current))) continue;
            ImpactChanged = true;
            ReviewExpiry = "Náhled už neplatí";
            ReviewSummary = current.Activity == ServiceActivity.Connections
                ? $"{current.Name} · Změnil se počet klientských spojení nebo chybí měření. Obnovte náhled."
                : current.Users == null
                ? $"{current.Name} · Měření počtu hráčů se přerušilo. Obnovte náhled před zásahem."
                : $"{current.Name} · Připojili se hráči. Obnovte náhled a ověřte dopad zásahu.";
            break;
        }
        _displayTargets = latest;
        for (int i = 0; i < latest.Length; i++) ReviewRows[i].Update(latest[i]);
    }

    [RelayCommand]
    private async Task RenewPreview()
    {
        if (!ImpactChanged || Busy || _review is not { } plan || _session == null) return;
        var valid = Valid(_session.ReadMonitoring(), plan, allowExpired: ReviewExpired);
        CancelService();
        if (valid) await PreviewService(plan.Action == "RestartPolicy" && plan.Targets.Any(t => t.ServiceId == plan.ServiceId && !t.RestartPersisted && t.RestartEnabled == plan.Enabled) ? "RepairRestart" : plan.Action);
        else Message = "Náhled již není platný. Ověřte cíl zásahu.";
    }

    private bool Valid(MonitoringFrame frame, ServiceActionPlan plan, bool allowExpired = false)
    {
        if (!CanReadServices || frame.Source != MonitoringSource.Live || _reviewGeneration != frame.Generation ||
            plan.ServerEpoch != frame.Cursor.ServerEpoch || !allowExpired && plan.ExpiresUtc <= frame.ServerNow ||
            plan.AutoStart != frame.AutoStart || plan.ServiceId != 0 && plan.ServiceId != ActionTarget?.Id) return false;
        string? permission = plan.Action switch
        {
            "Stop" or "Restart" => "services.stop", "Start" => "services.start", "Reconnect" => "services.reconnect",
            "Recovery" or "Maintenance" when CanManageAutomation => "agents.automation",
            "RestartPolicy" => "services.restart-policy.write", "AutoStart" => "services.autostart.write", _ => null
        };
        if (_session is not IServiceManagement { SupportsServicePlans: true } management ||
            plan.Agent != management.ControlTarget ||
            plan.Agent != null && (!_session.Permissions.Contains("agents.control") || !_session.Permissions.Contains("agents.read")) ||
            plan.Action == "Restart" && (!DockerRestart || !_session.Permissions.Contains("services.start")) ||
            permission == null || !_session.Permissions.Contains(permission) ||
            !_session.Permissions.Contains("services.read") || !_session.Permissions.Contains("operations.read.own") ||
            plan.ServiceId != 0 && !plan.Targets.Any(t => t.ServiceId == plan.ServiceId) ||
            plan.Targets.DistinctBy(t => t.ServiceId).Count() != plan.Targets.Length) return false;
        if (plan.ServiceId != 0 && (ActionTarget is not { } target ||
            !CanSee(_session, target.GroupId) || !target.Target.Matches(frame))) return false;
        if (plan.ServiceId != 0 && (!frame.Services.TryGetValue(plan.ServiceId, out var selected) ||
            !ServiceBinding.Resolve(selected).Supports(plan.Action) ||
            selected.Automation?.Hold == "ReviewRequired" || plan.Automation?.Version != selected.Automation?.Version)) return false;
        if (plan.ServiceId == 0 && (!management.AllowsServiceGroup(null) || plan.Targets.Length != frame.Services.Count)) return false;
        if (plan.Targets.Any(t => !management.AllowsServiceGroup(t.GroupId))) return false;
        if (plan.WholeGroup && frame.Services.Values.Count(s =>
                s.GroupId == plan.Targets[0].GroupId && ServiceBinding.Resolve(s).Driver == ServiceDriver.Local) != plan.Targets.Length) return false;
        return plan.Targets.All(t => frame.Services.TryGetValue(t.ServiceId, out var s) && t.GroupId == s.GroupId &&
            (plan.Agent == null || s.Binding is { Driver: ServiceDriver.Agent } agent &&
                agent.NodeId == plan.Agent.NodeId && t.Lifecycle == agent.RegisteredId &&
                t.ProcessIdentity == agent.ProcessIdentity && frame.AgentFor(s) is { Link: AgentLink.Live } sample &&
                sample.ControllableIdentity == t.ProcessIdentity && sample.RegisteredId == t.Lifecycle) &&
            t.Name == s.Name && t.Activity == s.Activity && t.StatusCode == s.StatusCode && t.LinkGeneration == s.LinkGeneration &&
            t.Connected == (s.LinkState == "Connected") && t.Managed == (ServiceBinding.Resolve(s).Driver == ServiceDriver.Local) &&
            (ServiceBinding.Resolve(s).Driver == ServiceDriver.Docker ? t.Container != null && t.Container == s.HostLabel : t.Container == null) &&
            (!t.Managed || t.RestartEnabled == s.RestartEnabled && t.RestartPersisted == s.RestartPersisted));
    }

    [RelayCommand]
    private Task PreviewService(string action) => PrepareService(action, terminal: false);

    private Task PrepareService(string action, bool terminal) => Run(async session =>
    {
        if (TerminalCode != null || PanelOpen && !ManagingService || session is not IServiceManagement api || !CanReadServices ||
            ManagingService && action == "AutoStart") return;
        var frame = _session!.ReadMonitoring();
        if (action != "AutoStart" && (ActionTarget is not { } row || !row.Target.Matches(frame) ||
            !CanSee(_session, row.GroupId) || SessionContext.From(frame) != _context))
        {
            CheckNavigation(_session, frame, SessionContext.From(frame) != _context);
            return;
        }
        UpdateServiceActions(frame);
        var selected = frame.Services.GetValueOrDefault(ActionTarget?.Id ?? 0);
        if (action == "EndMaintenance")
        {
            if (selected?.Automation?.Maintenance != true || !OfferEndMaintenance)
            {
                Message = "Údržba už není aktivní. Zkontrolujte aktuální stav služby.";
                return;
            }
            action = "Maintenance";
        }
        // The repair button must never toggle a policy that was saved between refreshes.
        bool repairing = action == "RepairRestart";
        if (repairing)
        {
            if (!RepairRestart || selected == null)
            {
                Message = selected?.RestartPersisted == true
                    ? $"{selected.Name}   ·   Nastavení restartu už je uložené."
                    : "Oprava už není dostupná. Zkontrolujte aktuální stav služby.";
                return;
            }
            action = "RestartPolicy";
        }
        else if (action == "RestartPolicy" && RepairRestart) return;
        bool? enabled = action switch
        {
            "Recovery" => !selected?.Automation?.Recovery,
            "Maintenance" => !selected?.Automation?.Maintenance,
            "AutoStart" => !frame.AutoStart.Enabled,
            "RestartPolicy" => selected?.RestartPersisted == false ? selected.RestartEnabled : !selected?.RestartEnabled,
            _ => null
        };
        bool allowed = action switch
        {
            "Start" => CanStart, "Stop" => CanStop, "Restart" => DockerRestart, "Reconnect" => CanReconnect,
            "Recovery" or "Maintenance" => CanManageAutomation,
            "AutoStart" => CanAuto, "RestartPolicy" => CanRestart, _ => false
        };
        if (!allowed || action != "AutoStart" && !HasServiceActions) return;
        var revision = _selectionRevision;
        var query = new ServiceActionQuery(Guid.NewGuid(), action == "AutoStart" ? 0 : selected!.Id, action, enabled)
            { Agent = api.ControlTarget, RegisteredId = selected?.Binding?.RegisteredId };
        ServiceActionPlan plan;
        try { plan = await api.PreviewServiceActionAsync(query, _stop.Token); }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stop.IsCancellationRequested)
        {
            if (_session != session || query.ServiceId != 0 && revision != _selectionRevision) return;
            var targetLabel = query.ServiceId == 0 ? "AutoStart" : selected!.Name;
            var reason = ex is ControlException error && ReasonText(error.Code) != error.Code
                ? ReasonText(error.Code) : "Ověřte spojení s Orchestratorem a zkuste vytvořit nový náhled.";
            Message = $"{targetLabel}   ·   Náhled se nepodařilo vytvořit. {reason}";
            return;
        }
        if (_session != session || query.ServiceId != 0 && revision != _selectionRevision) return;
        _reviewGeneration = frame.Generation;
        var latest = _session.ReadMonitoring();
        if (plan.ServiceId != query.ServiceId || plan.Action != action || plan.Enabled != enabled ||
            repairing && !plan.Targets.Any(t => t.ServiceId == query.ServiceId && !t.RestartPersisted && t.RestartEnabled == enabled) ||
            !Valid(latest, plan))
        {
            Message = "Stav služby se změnil. Počkejte na aktuální snímek.";
            return;
        }
        _review = plan;
        if (terminal)
        {
            TerminalCode = plan.PlanId.ToString("N")[..8];
            _terminalRevision = Output.SessionRevision;
        }
        ProgressOpen = false;
        ServiceReview = plan.ServiceId != 0;
        ReviewQuestion = plan.Action switch
        {
            "Stop" => "Zastavit službu?", "Start" => "Spustit službu?", "Restart" => "Restartovat službu?",
            "AutoStart" => ActionName(plan) + " v celém prostředí?",
            _ => ActionName(plan) + "?"
        };
        var target = plan.Targets.FirstOrDefault(t => t.ServiceId == plan.ServiceId);
        ConfirmLabel = ActionName(plan);
        string group = target == null ? "" : latest.Groups.GetValueOrDefault(target.GroupId, target.GroupId.ToString());
        ReviewTitle = target == null ? $"{ConfirmLabel} prostředí?" : action switch
        {
            "Stop" or "Start" or "Restart" => $"{ConfirmLabel} {target.Name} ve skupině {group}?",
            "Reconnect" => $"Obnovit spojení se službou {target.Name} ve skupině {group}?",
            _ => $"{ConfirmLabel} služby {target.Name} ve skupině {group}?"
        };
        if (plan.Agent != null)
            ReviewTitle = $"{selected!.HostLabel}  ·  {ReviewTitle}";
        if (target != null && target.Name.Length <= 24 && action is "Start" or "Stop" or "Restart")
            ConfirmLabel += $" {target.Name}";
        Destructive = action is "Stop" or "Restart";
        RemoteInterruption = Destructive && plan.Agent != null;
        int disabled = plan.Targets.Count(t => t.Managed && t.RestartEnabled);
        ReviewSummary = action switch
        {
            "Recovery" when enabled == true => "Orchestrátor bude službu automaticky spouštět, i když 4OpenAdmin zavřete.",
            "Recovery" => "Po zastavení bude služba čekat na ruční spuštění.",
            "Maintenance" when enabled == true => "Během údržby se automatická obnova pozastaví. Službu můžete dál ovládat ručně.",
            "Maintenance" => "Služba se vrátí do běžného provozního režimu.",
            "Stop" when plan.Automation?.Recovery == true => "4OpenAgent zastaví službu a Orchestrátor vypne její automatickou obnovu.",
            "Stop" when plan.Agent != null => "4OpenAgent zastaví vybranou službu. Ostatní procesy zůstanou beze změny.",
            "Restart" when plan.Agent != null => "4OpenAgent zastaví a znovu spustí vybranou službu.",
            "Start" when plan.Agent != null => "4OpenAgent spustí existující kontejner vybrané služby.",
            "Stop" when target?.Container != null => $"Docker zastaví kontejner {target.Container}. Ostatní kontejnery nedostanou příkaz k zastavení.",
            "Start" when target?.Container != null => $"Docker spustí stávající kontejner {target.Container}.",
            "Restart" => $"Docker zastaví a znovu spustí kontejner {target!.Container}.",
            "Stop" => $"Zastaví se 1 proces   ·   Automatický restart se vypne u {disabled} " +
                (disabled == 1 ? "služby" : "služeb"),
            "Start" => "Spustí se 1 proces s povoleným automatickým restartem.",
            "Reconnect" => "Původní spojení se uzavře. Proces se nezastaví.",
            "RestartPolicy" when target?.RestartEnabled == enabled => "Uloží se současné nastavení automatického restartu.",
            "RestartPolicy" => "Změní se automatický restart jedné služby.",
            _ => $"Celé prostředí   ·   Způsobilé služby ke spuštění při zapnutém AutoStartu  {plan.Targets.Count(Eligible)}"
        };
        ReviewPolicyHeading = plan.Automation == null ? "Restart" : "Obnova";
        ImpactHeading = target?.Activity switch
        {
            ServiceActivity.Connections => "Spojení", ServiceActivity.LogEvents => "Aktivita",
            _ => plan.Targets.Any(t => t.Activity != ServiceActivity.Players) ? "Aktivita" : "Hráči"
        };
        ReviewWarning = action switch
        {
            "Maintenance" when enabled == true && selected?.TypeId == (byte)InstanceServiceKind.World =>
                "Pozastaví se také automatické spouštění Map tohoto serveru. Běžící služby zůstanou v provozu.",
            "Maintenance" when enabled == false && selected?.TypeId == (byte)InstanceServiceKind.World =>
                plan.Automation?.Recovery == true
                    ? "Pokud World stojí, může se automaticky spustit. Jakmile bude připravený, mohou se spustit i Mapy se zapnutou obnovou."
                    : "Po ověření Worldu se mohou spustit Mapy se zapnutou obnovou.",
            "Maintenance" when enabled == false && plan.Automation?.Recovery == true =>
                "Pokud služba stojí, může se po ověření podmínek automaticky spustit.",
            "Maintenance" => "Samotná změna údržby žádný proces nezastaví.",
            "Recovery" when enabled == true && plan.Automation?.Maintenance == true =>
                "Obnova počká na ukončení údržby.",
            "Recovery" when enabled == true && selected?.TypeId == (byte)InstanceServiceKind.Map =>
                "Zastavená Mapa se spustí až po ověření Worldu. Ruční zastavení v 4OpenAdmin obnovu vypne.",
            "Recovery" when enabled == true => "Služba se může spustit i teď, pokud stojí. Ruční zastavení v 4OpenAdmin obnovu vypne.",
            "Recovery" => "Běžící proces zůstane v provozu.",
            "Stop" or "Restart" when target?.Container == "loginsvr" || plan.Agent != null && selected?.TypeId == (byte)InstanceServiceKind.Login =>
                "Nová přihlášení do hry budou nedostupná. Probíhající přihlášení se mohou přerušit.",
            "Stop" or "Restart" when target?.Container == "patchsvr" || plan.Agent != null && selected?.TypeId == (byte)InstanceServiceKind.Patch =>
                "Launcher nebude moci ověřit verzi klienta ani načíst seznam aktualizací.",
            "Stop" or "Restart" when target?.Container == "logsvr" || plan.Agent != null && selected?.TypeId == (byte)InstanceServiceKind.TLog =>
                "Zprávy odeslané během odstávky TLogu se ztratí. UDP nezajišťuje opakované doručení.",
            "Stop" or "Restart" when plan.Agent != null && selected?.TypeId == (byte)InstanceServiceKind.World =>
                $"Výpadek může odpojit hráče na serveru {group}.",
            "Stop" or "Restart" when target?.Container == "worldsvr" =>
                "Přeruší se spojení s Worldem. Výpadek může ovlivnit Mapu a odpojit hráče celé skupiny.",
            "Stop" or "Restart" when target?.Container == "mapsvr" || plan.Agent != null && selected?.TypeId == (byte)InstanceServiceKind.Map =>
                "Hráči připojení k této Mapě mohou být odpojeni. Po spuštění zkontrolujte spojení s Worldem.",
            "Restart" => "Během restartu bude služba dočasně nedostupná.",
            "Stop" when plan.WholeGroup => "Po údržbě zkontrolujte restart ostatních služeb ve skupině. Počty hráčů se mohou překrývat.",
            "Stop" => "Po zastavení se služba automaticky nespustí.",
            "Start" when plan.Agent != null => "Po spuštění ověřte dostupnost služby v přehledu.",
            "Start" or "Reconnect" => "Nové spojení ověříme až po první odpovědi služby.",
            "RestartPolicy" when enabled == true && plan.AutoStart.Enabled && target!.StatusCode == 1 =>
                "AutoStart je zapnutý. Proces se může spustit v příštím cyklu.",
            "RestartPolicy" => "Ostatní služby ve skupině zůstanou beze změny.",
            _ when enabled == true => "Zastavené služby s povoleným restartem se mohou spustit v příštím cyklu.",
            _ => "Běžící procesy se nezastaví."
        };
        _displayTargets = plan.Targets.OrderByDescending(t => t.ServiceId == plan.ServiceId).ToArray();
        ReviewRows = _displayTargets.Select(t => Impact(plan, t)).ToArray();
        Reviewing = true;
        ManagingService = false;
        UpdateServiceActions(latest);
    });

    private static ReviewRow Impact(ServiceActionPlan plan, ServiceActionTarget t)
    {
        bool selected = t.ServiceId == plan.ServiceId;
        string process = (plan.Action, selected) switch
        {
            ("Recovery", true) when plan.Enabled == true && plan.Automation?.Maintenance == false && t.StatusCode == 1 => "Může se spustit",
            ("Maintenance", true) when plan.Enabled == false && plan.Automation?.Recovery == true && t.StatusCode == 1 => "Může se spustit",
            ("Stop", true) => "Zastaví se", ("Start", true) => "Spustí se", ("Restart", true) => "Restartuje se",
            ("AutoStart", _) when plan.Enabled == true && Eligible(t) => "Může se spustit",
            _ when plan.Agent != null => "Bez zásahu",
            _ when !t.Managed && t.Container == null => "Pouze sledování",
            _ => t.StatusCode switch { 4 => "Poběží dál", 1 => "Zastaven", _ => "Beze změny" }
        };
        bool? desired = plan.Action switch
        {
            "Start" => true, "Stop" => false, "RestartPolicy" => plan.Enabled, _ => null
        };
        string restart = t.Container != null ? "Řídí Docker" : !t.Managed ? "—" : desired != null && t.RestartEnabled != desired ?
            (desired.Value ? "Zapne se" : "Vypne se") :
            (t.RestartEnabled ? "Povolen" : "Zakázán") + (t.RestartPersisted ? "" : " · neuložen");
        if (selected && plan.Automation is { } automation)
            restart = plan.Action switch
            {
                "Recovery" => plan.Enabled == true ? "Zapne se" : "Vypne se",
                "Maintenance" when automation.Recovery => plan.Enabled == true ? "Pozastaví se" : "Obnoví se",
                "Stop" when automation.Recovery => "Vypne se",
                _ => AutomationText.State(automation)
            };
        bool related = plan.Agent != null && !selected;
        string effect = related ? "Služba nedostane příkaz. Může ztratit spojení s herním světem." :
            plan.Automation != null ? $"{process}   ·   Obnova: {restart}" :
            t.Managed ? $"{process}   ·   Restart: {restart}" : process;
        var row = new ReviewRow(t.Name, process, restart, selected && plan.Action is "Stop" or "Restart")
            { Effect = effect };
        row.Update(t);
        return row;
    }

    private static bool Eligible(ServiceActionTarget t) => t.Managed && t.RestartEnabled && t.StatusCode == 1;

    private static string ActionName(ServiceActionPlan plan) => plan.Action switch
    {
        "Recovery" => plan.Enabled == true ? "Zapnout obnovu" : "Vypnout obnovu",
        "Maintenance" => plan.Enabled == true ? "Zahájit údržbu" : "Ukončit údržbu",
        "Start" when plan.Automatic => "Automatická obnova",
        "Start" => "Spustit", "Stop" => "Zastavit", "Restart" => "Restartovat", "Reconnect" => "Obnovit spojení",
        "RestartPolicy" when plan.Targets.Any(t => t.ServiceId == plan.ServiceId && t.RestartEnabled == plan.Enabled)
            => "Opravit uložení restartu",
        "RestartPolicy" => plan.Enabled == true ? "Povolit restart" : "Zakázat restart",
        _ => plan.Enabled == true ? "Zapnout AutoStart" : "Vypnout AutoStart"
    };

    [RelayCommand]
    private void CancelService()
    {
        Reviewing = ReviewExpired = ServiceReview = false;
        ReviewQuestion = "";
        TerminalCode = null;
        _review = null;
        _displayTargets = [];
        ImpactChanged = false;
        ReviewRows = [];
        Destructive = RemoteInterruption = false;
        ReviewTitle = ReviewSummary = ReviewWarning = ReviewExpiry = ConfirmLabel = "";
    }
}
