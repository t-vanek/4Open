using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Control.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed record ReviewRow(string Service, string Process, string Restart, string Players, string Measured, bool Stopping);

public sealed partial class Workspace
{
    [ObservableProperty] private string autoState = "", actionNotice = "";
    [ObservableProperty] private bool repairRestart, showRestartOption;
    [ObservableProperty] private bool moreActions, suggestReconnect, expandedActions;
    [ObservableProperty] private bool canReadGame, canReadServices, showActions, reviewing;
    [ObservableProperty] private bool canStart, canStop, canReconnect, canRestart, canAuto;
    [ObservableProperty] private bool dockerStop, dockerRestart;
    [ObservableProperty] private string startHint = "", stopHint = "", reconnectHint = "", restartHint = "", autoHint = "";
    [ObservableProperty] private string autoLabel = "", restartLabel = "", reviewTitle = "", reviewWarning = "",
        reviewSummary = "", reviewExpiry = "", confirmLabel = "";
    [ObservableProperty] private ReviewRow[] reviewRows = [];
    [ObservableProperty] private bool destructive;
    private ServiceActionPlan? _review;
    private long _reviewGeneration;
    private long _selectionRevision;

    private void SelectionChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(Services.Selected)) return;
        ExpandedActions = false;
        _selectionRevision++;
        if (_review is { ServiceId: not 0 }) CancelService();
        if (_session != null) UpdateServiceActions(_session.ReadMonitoring());
    }

    private void UpdateServiceActions(MonitoringFrame frame)
    {
        if (_session is not { } session) return;
        var management = session as IServiceManagement;
        bool supported = management?.SupportsServicePlans == true;
        CanReadServices = supported && session.Permissions.Contains("operations.read.own");
        if (!CanReadServices || !session.Permissions.Contains("services.read") ||
            _hideSubmission != 0 && Environment.TickCount64 >= _hideSubmission) ClearSubmission();
        var selected = frame.Services.GetValueOrDefault(Services.Selected?.Id ?? 0);
        ShowActions = selected != null;
        bool outsideGroup = selected != null && management?.AllowsServiceGroup(selected.GroupId) == false;
        string Reason(string permission)
        {
            if (management?.SupportsServicePlans != true) return "Pro ovládání je potřeba TControl preview.7 nebo novější.";
            if (frame.Source != MonitoringSource.Live) return "Čekáme na aktuální data TControlu.";
            if (!CanReadServices || !session.Permissions.Contains("services.read") || !session.Permissions.Contains(permission))
                return "Chybí oprávnění.";
            if (permission == "services.autostart.write")
                return management.AllowsServiceGroup(null) ? "" : "AutoStart vyžaduje oprávnění pro celé prostředí.";
            return outsideGroup ? "Tuto skupinu můžete pouze sledovat." : "";
        }
        bool container = selected?.ControlMode == "Docker";
        bool dockerOnly = frame.Services.Count > 0 && frame.Services.Values.All(s => s.ControlMode == "Docker");
        string Managed(string permission) => Reason(permission) is { Length: > 0 } why ? why :
            !container && selected?.ControlMode != "Managed" ? "TControl tento proces nespravuje." : "";
        StartHint = Managed("services.start") is { Length: > 0 } a ? a :
            selected is { StatusCode: 1, LinkState: "Disconnected" } ? "" : "Spustit lze jen zastavený proces.";
        StopHint = Managed("services.stop") is { Length: > 0 } b ? b :
            selected?.StatusCode == 4 ? "" : "Zastavit lze jen běžící proces.";
        ReconnectHint = Reason("services.reconnect") is { Length: > 0 } c ? c :
            selected is { LinkState: "Connected", LinkGeneration: > 0 } ? "" : "Chybí ověřené spojení.";
        RestartHint = Managed("services.restart-policy.write") is { Length: > 0 } d ? d :
            selected?.RestartEnabled == null ? "Nastavení restartu není známé." : "";
        AutoHint = dockerOnly ? "Spouštění kontejnerů řídí Docker." : Reason("services.autostart.write");
        CanStart = StartHint == "";
        CanStop = StopHint == "";
        DockerStop = container && CanStop;
        DockerRestart = DockerStop && Reason("services.start") == "";
        CanReconnect = ReconnectHint == "";
        CanRestart = RestartHint == "";
        CanAuto = AutoHint == "";
        AutoState = dockerOnly ? "Řídí Docker" : frame.AutoStart.Enabled ? "Zapnutý" : "Vypnutý";
        RepairRestart = CanRestart && selected?.RestartPersisted == false;
        ShowRestartOption = CanRestart && !RepairRestart;
        MoreActions = ShowRestartOption || CanStop && !container;
        SuggestReconnect = CanReconnect && Services.Selected?.Health.Response == ServiceResponse.Timeout;
        ActionNotice = frame.Source != MonitoringSource.Live ? "Zásahy vyžadují aktuální snímek." :
            container && selected!.StatusCode == uint.MaxValue ? "Stav kontejneru nelze ověřit. Zkontrolujte pomocnou službu Dockeru." :
            container && (DockerStop || CanStart) ? $"Docker   ·   {selected!.HostLabel}" :
            CanStart || CanReconnect || RepairRestart || MoreActions ? "" :
            outsideGroup || !supported || !CanReadServices || !session.Permissions.Any(x => x is "services.start" or "services.stop" or
                "services.reconnect" or "services.restart-policy.write") ? "Pouze čtení" : "V tomto stavu není k dispozici žádný zásah.";
        AutoLabel = frame.AutoStart.Enabled ? "Vypnout AutoStart" : "Zapnout AutoStart";
        RestartLabel = selected?.RestartPersisted == false ? "Opravit uložení restartu" : selected?.RestartEnabled switch
        {
            true => "Zakázat restart", false => "Povolit restart", _ => "Automatický restart"
        };

        if (_review is not { } plan) return;
        if (!Valid(frame, plan))
        {
            CancelService();
            Message = "Náhled už není aktuální. Zkontrolujte cíl a vytvořte nový náhled.";
        }
        else ReviewExpiry = $"Platí ještě {Math.Ceiling((plan.ExpiresUtc - frame.ServerNow).TotalSeconds)} s";
    }

    private bool Valid(MonitoringFrame frame, ServiceActionPlan plan)
    {
        if (!CanReadServices || frame.Source != MonitoringSource.Live || _reviewGeneration != frame.Generation ||
            plan.ServerEpoch != frame.Cursor.ServerEpoch || plan.ExpiresUtc <= frame.ServerNow ||
            plan.AutoStart != frame.AutoStart || plan.ServiceId != 0 && plan.ServiceId != Services.Selected?.Id) return false;
        string? permission = plan.Action switch
        {
            "Stop" or "Restart" => "services.stop", "Start" => "services.start", "Reconnect" => "services.reconnect",
            "RestartPolicy" => "services.restart-policy.write", "AutoStart" => "services.autostart.write", _ => null
        };
        if (_session is not IServiceManagement { SupportsServicePlans: true } management ||
            plan.Action == "Restart" && !DockerRestart ||
            permission == null || !_session.Permissions.Contains(permission) ||
            !_session.Permissions.Contains("services.read") || !_session.Permissions.Contains("operations.read.own") ||
            plan.ServiceId != 0 && !plan.Targets.Any(t => t.ServiceId == plan.ServiceId) ||
            plan.Targets.DistinctBy(t => t.ServiceId).Count() != plan.Targets.Length) return false;
        if (plan.ServiceId == 0 && (!management.AllowsServiceGroup(null) || plan.Targets.Length != frame.Services.Count)) return false;
        if (plan.Targets.Any(t => !management.AllowsServiceGroup(t.GroupId))) return false;
        if (plan.WholeGroup && frame.Services.Values.Count(s =>
                s.GroupId == plan.Targets[0].GroupId && s.ControlMode == "Managed") != plan.Targets.Length) return false;
        return plan.Targets.All(t => frame.Services.TryGetValue(t.ServiceId, out var s) && t.GroupId == s.GroupId &&
            t.Name == s.Name && t.StatusCode == s.StatusCode && t.LinkGeneration == s.LinkGeneration &&
            t.Connected == (s.LinkState == "Connected") && t.Managed == (s.ControlMode == "Managed") &&
            (s.ControlMode == "Docker" ? t.Container != null && t.Container == s.HostLabel : t.Container == null) &&
            (!t.Managed || t.RestartEnabled == s.RestartEnabled && t.RestartPersisted == s.RestartPersisted));
    }

    [RelayCommand]
    private Task PreviewService(string action) => Run(async session =>
    {
        if (Reviewing || session is not IServiceManagement api || !CanReadServices) return;
        var frame = _session!.ReadMonitoring();
        UpdateServiceActions(frame);
        var selected = frame.Services.GetValueOrDefault(Services.Selected?.Id ?? 0);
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
            "AutoStart" => !frame.AutoStart.Enabled,
            "RestartPolicy" => selected?.RestartPersisted == false ? selected.RestartEnabled : !selected?.RestartEnabled,
            _ => null
        };
        bool allowed = action switch
        {
            "Start" => CanStart, "Stop" => CanStop, "Restart" => DockerRestart, "Reconnect" => CanReconnect,
            "AutoStart" => CanAuto, "RestartPolicy" => CanRestart, _ => false
        };
        if (!allowed) return;
        var revision = _selectionRevision;
        var query = new ServiceActionQuery(Guid.NewGuid(), action == "AutoStart" ? 0 : selected!.Id, action, enabled);
        ServiceActionPlan plan;
        try { plan = await api.PreviewServiceActionAsync(query, _stop.Token); }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stop.IsCancellationRequested)
        {
            if (_session != session || query.ServiceId != 0 && revision != _selectionRevision) return;
            var targetLabel = query.ServiceId == 0 ? "AutoStart" : selected!.Name;
            var reason = ex is ControlException error && ReasonText(error.Code) != error.Code
                ? ReasonText(error.Code) : "Ověřte spojení s TControlem a zkuste vytvořit nový náhled.";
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
        var target = plan.Targets.FirstOrDefault(t => t.ServiceId == plan.ServiceId);
        ConfirmLabel = ActionName(plan);
        string group = target == null ? "" : latest.Groups.GetValueOrDefault(target.GroupId, target.GroupId.ToString());
        ReviewTitle = target == null ? $"{ConfirmLabel} prostředí?" : action switch
        {
            "Stop" or "Start" or "Restart" => $"{ConfirmLabel} {target.Name} ve skupině {group}?",
            "Reconnect" => $"Obnovit spojení se službou {target.Name} ve skupině {group}?",
            _ => $"{ConfirmLabel} služby {target.Name} ve skupině {group}?"
        };
        if (target != null && target.Name.Length <= 24 && action is "Start" or "Stop" or "Restart")
            ConfirmLabel += $" {target.Name}";
        Destructive = action is "Stop" or "Restart";
        int disabled = plan.Targets.Count(t => t.Managed && t.RestartEnabled);
        ReviewSummary = action switch
        {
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
        ReviewWarning = action switch
        {
            "Stop" or "Restart" when target?.Container == "worldsvr" =>
                "Přeruší se spojení s Worldem. Výpadek může ovlivnit Mapu a odpojit hráče celé skupiny.",
            "Stop" or "Restart" when target?.Container == "mapsvr" =>
                "Hráči připojení k této Mapě mohou být odpojeni. Po spuštění zkontrolujte spojení s Worldem.",
            "Stop" when plan.WholeGroup => "Po údržbě zkontrolujte restart ostatních služeb ve skupině. Počty hráčů se mohou překrývat.",
            "Stop" => "Po zastavení se služba automaticky nespustí.",
            "Start" or "Reconnect" => "Nové spojení ověříme až po první odpovědi služby.",
            "RestartPolicy" when enabled == true && plan.AutoStart.Enabled && target!.StatusCode == 1 =>
                "AutoStart je zapnutý. Proces se může spustit v příštím cyklu.",
            "RestartPolicy" => "Ostatní služby ve skupině zůstanou beze změny.",
            _ when enabled == true => "Zastavené služby s povoleným restartem se mohou spustit v příštím cyklu.",
            _ => "Běžící procesy se nezastaví."
        };
        ReviewRows = plan.Targets.OrderByDescending(t => t.ServiceId == plan.ServiceId)
            .Select(t => Impact(plan, t)).ToArray();
        ExpandedActions = false;
        Reviewing = true;
        UpdateServiceActions(latest);
    });

    private static ReviewRow Impact(ServiceActionPlan plan, ServiceActionTarget t)
    {
        bool selected = t.ServiceId == plan.ServiceId;
        string process = (plan.Action, selected) switch
        {
            ("Stop", true) => "Zastaví se", ("Start", true) => "Spustí se", ("Restart", true) => "Restartuje se",
            ("AutoStart", _) when plan.Enabled == true && Eligible(t) => "Může se spustit",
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
        return new($"{t.Name}  ·  #{t.ServiceId}", process, restart,
            t.Users?.ToString() ?? "—", t.MeasuredAtUtc?.ToLocalTime().ToString("HH:mm:ss") ?? "",
            selected && plan.Action is "Stop" or "Restart");
    }

    private static bool Eligible(ServiceActionTarget t) => t.Managed && t.RestartEnabled && t.StatusCode == 1;

    private static string ActionName(ServiceActionPlan plan) => plan.Action switch
    {
        "Start" => "Spustit", "Stop" => "Zastavit", "Restart" => "Restartovat", "Reconnect" => "Obnovit spojení",
        "RestartPolicy" when plan.Targets.Any(t => t.ServiceId == plan.ServiceId && t.RestartEnabled == plan.Enabled)
            => "Opravit uložení restartu",
        "RestartPolicy" => plan.Enabled == true ? "Povolit restart" : "Zakázat restart",
        _ => plan.Enabled == true ? "Zapnout AutoStart" : "Vypnout AutoStart"
    };

    [RelayCommand]
    private void CancelService()
    {
        Reviewing = false;
        _review = null;
        ReviewRows = [];
        Destructive = false;
        ReviewTitle = ReviewSummary = ReviewWarning = ReviewExpiry = ConfirmLabel = "";
    }
}
