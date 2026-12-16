using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PanelOpen))]
    [NotifyPropertyChangedFor(nameof(HasServiceScope))]
    private bool managingService;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PanelOpen))]
    private bool choosingService;
    [ObservableProperty] private bool submittingService;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PanelOpen)), NotifyPropertyChangedFor(nameof(ShowingReview))]
    private bool reviewExpired;
    [ObservableProperty] private bool hasServiceActions, showPolicyOptions, showProcessOptions, hasServiceNotice;
    [ObservableProperty] private string serviceAccess = "", noticeTitle = "", noticeText = "";
    [ObservableProperty] private bool hasQuickAction;
    [ObservableProperty] private bool offerWorld, offerStart, offerEndMaintenance, offerReconnect;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasServiceScope))] private bool serviceReview;
    [ObservableProperty] private string panelTarget = "", recoveryDescription = "", maintenanceDescription = "", stopDescription = "";
    public bool HasServiceScope => ManagingService || ServiceReview;
    [ObservableProperty] private string reviewQuestion = "";
    public bool ShowingReview => (Reviewing || ReviewExpired) && TerminalCode == null;
    public bool PanelOpen => ShowingReview || ManagingService || ChoosingService;

    [RelayCommand]
    private void ManageService()
    {
        if (Busy || PanelOpen || Page is not (0 or 8) || !HasServiceActions || ActionTarget == null) return;
        if (Page == 8 && (!CanNavigate || !ActionTarget.Target.Matches(_session!.ReadMonitoring()))) return;
        if (TerminalCode != null) CancelService();
        Notifications.IsOpen = false;
        ProgressOpen = false;
        ManagingService = true;
    }

    [RelayCommand]
    internal void CloseServicePanel()
    {
        if (ProgressOpen && !PanelOpen) { HideProgress(); return; }
        // A late preview cannot reopen a sheet the operator already dismissed.
        _selectionRevision++;
        ManagingService = ChoosingService = false;
        CancelService();
    }

    [RelayCommand]
    internal void BackToManagement()
    {
        var reopen = ShowingReview && ServiceReview && HasServiceActions && Page is 0 or 8;
        CloseServicePanel();
        if (reopen) ManagingService = true;
    }

    [RelayCommand]
    private void OpenServiceWorld()
    {
        if (OfferWorld && Services.RelatedServices is [var world] && world.IsWorld)
            SelectService(world);
    }

    private ServiceRowViewModel? ParentWorld(ServiceRowViewModel? row) =>
        row?.IsMap == true && Services.RelatedTo(row) is [{ IsWorld: true } world] ? world : null;

    private static bool WorldStopped(MonitoringFrame frame, ServiceRowViewModel? world) =>
        world?.Health.Process == ServiceStatus.Stopped && frame.Services.TryGetValue(world.Id, out var parentService) &&
        world.Target.Matches(frame) && frame.AgentFor(parentService)?.Link == AgentLink.Live;

    private void UpdateServicePanel(MonitoringFrame frame, Service? service, bool mayWrite)
    {
        var row = ActionTarget;
        var rule = service?.Automation;
        var live = frame.Source == MonitoringSource.Live;
        bool remote = service != null && ServiceBinding.Resolve(service).Source == ProcessSource.Agent;
        bool agentReady = !remote || frame.AgentFor(service!)?.Link == AgentLink.Live;
        var blocked = rule?.Hold == "ReviewRequired";
        var world = ParentWorld(row);
        bool worldStopped = remote && WorldStopped(frame, world);
        if (worldStopped) CanStart = DockerRestart = false;
        ShowPolicyOptions = CanManageAutomation || ShowRestartOption || RepairRestart;
        ShowProcessOptions = CanStart || CanStop || CanReconnect || DockerRestart;
        HasServiceActions = service != null && live && agentReady && !blocked && mayWrite &&
            (ShowPolicyOptions || ShowProcessOptions);
        if (!HasServiceActions) ManagingService = false;
        ServiceAccess = !live || !agentReady || blocked ? "Ovládání nedostupné" :
            !mayWrite || remote && !CanManageAutomation && !ShowProcessOptions ? "Pouze čtení" : "Bez dostupných akcí";

        var maintenance = row?.InMaintenance == true;
        var host = !string.IsNullOrWhiteSpace(service?.HostLabel) && service.HostLabel != EnvironmentLabel
            ? $"   ·   {service.HostLabel}" : "";
        PanelTarget = row == null ? "" : $"{row.ServiceGroup}   ·   {service?.Name ?? row.Name}{host}   ·   {row.NavigationStatus}";
        RecoveryDescription = maintenance && rule?.Recovery == true ? "Počká na konec údržby." :
            rule?.Recovery == true ? "Po výpadku službu znovu spustí." : "Spuštění je na správci.";
        MaintenanceDescription = maintenance ? "Ukončit údržbu služby." : "Pozastaví automatické spouštění.";
        StopDescription = rule?.Recovery == true ? "Vypne také automatickou obnovu." :
            remote || DockerStop ? "Přeruší provoz služby." : "Před zastavením ověřte vliv na automatický restart.";
        var wait = live && agentReady && (rule?.Hold == "World" || worldStopped);
        OfferWorld = !blocked && wait && world != null && !maintenance;
        OfferEndMaintenance = HasServiceActions && maintenance && CanManageAutomation;
        OfferStart = HasServiceActions && CanStart && !wait && !maintenance && !RepairRestart &&
            rule is not { Recovery: true, Hold: not null };
        OfferReconnect = HasServiceActions && SuggestReconnect && !maintenance && !wait && !RepairRestart;
        HasQuickAction = OfferEndMaintenance || OfferWorld || OfferStart || OfferReconnect || RepairRestart;

        NoticeTitle = NoticeText = "";
        if (live && row != null && service != null)
        {
            if (!agentReady) (NoticeTitle, NoticeText) = ("Chybí aktuální hlášení agenta", "Před zásahem vyčkejte na ověření stavu služby.");
            else if (blocked) (NoticeTitle, NoticeText) = ("Výsledek zásahu vyžaduje kontrolu", ReasonText("ReviewRequired"));
            else if (maintenance && !row.HasIssue)
                (NoticeTitle, NoticeText) = ("Probíhá údržba", row.IsWorld
                    ? "Automatické spouštění světa i jeho mapových služeb je pozastavené."
                    : AutomationText.Describe(rule!));
            else if (wait)
                (NoticeTitle, NoticeText) = worldStopped
                    ? ("Herní svět je zastavený", row.Health.Process == ServiceStatus.Running
                        ? "Mapa potřebuje pro spojení běžící herní svět." : "Nejdřív spusťte herní svět tohoto serveru.")
                    : ("Mapa čeká na herní svět", AutomationText.Describe(rule!));
            else if (rule is { Recovery: true, Hold: not null } && !maintenance)
                (NoticeTitle, NoticeText) = ("Automatická obnova", AutomationText.Describe(rule));
            else if (rule?.Recovery == false && row.Issue?.Problem.Code == ServiceIssueCode.AgentStopped)
                (NoticeTitle, NoticeText) = ("Služba je zastavená", "Automatická obnova je vypnutá. Službu musí spustit správce.");
            else if (row.HasIssue || !row.Operational)
                (NoticeTitle, NoticeText) = (row.StateExplanation, row.Issue?.Next ?? "");
        }
        HasServiceNotice = NoticeTitle.Length != 0 || HasQuickAction;
    }
}
