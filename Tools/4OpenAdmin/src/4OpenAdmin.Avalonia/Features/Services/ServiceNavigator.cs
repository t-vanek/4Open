using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed partial class ServiceRowViewModel
{
    [ObservableProperty] private bool currentService;
    [ObservableProperty] private string? railSection;
    [ObservableProperty] private string serviceGroup = "", reading = "", maintenanceState = "";
    [ObservableProperty] private bool hasAutomation, inMaintenance, recoveryActive, waitingForWorld;
    [ObservableProperty] private string navigationStatus = "";

    internal void UpdateNavigator(MonitoringFrame frame, Service service)
    {
        ServiceGroup = GroupId == 0 ? "Společné služby" : ShortGroup;
        HasAutomation = service.Automation != null;
        bool verified = frame.Source == MonitoringSource.Live && frame.AgentFor(service)?.Link == AgentLink.Live;
        InMaintenance = verified && service.Automation?.Maintenance == true;
        RecoveryActive = verified && service.Automation is { Recovery: true, Maintenance: false };
        MaintenanceState = !verified ? "—" : InMaintenance ? "Aktivní" : "Neaktivní";
        WaitingForWorld = verified && IsMap && service.Automation?.Hold == "World";
        NavigationStatus = WaitingForWorld ? "Čeká na svět" : StateLabel;
        Reading = Good ? $"Odpověď {Reply}" : $"Proces · {Process}";
        if (HasAutomation && !verified) Restart = "—";
    }
}

public sealed partial class ServicesViewModel
{
    // This selector always covers the visible instance. Browsing it never rewrites table filters.
    [ObservableProperty] private ServiceRowViewModel[] navigatorRows = [], relatedServices = [];
    [ObservableProperty] private bool needsAttentionOnly;
    [ObservableProperty] private string relatedHeading = "", chartPeriod = "", chartStart = "", chartEnd = "";
    [ObservableProperty] private int attentionCount;

    partial void OnNeedsAttentionOnlyChanged(bool value) => UpdateNavigator();

    internal ServiceRowViewModel[] RelatedTo(ServiceRowViewModel source) =>
        _all.Where(r => r.GroupId == source.GroupId && r != source &&
            (source.IsWorld && r.IsMap || source.IsMap && r.IsWorld)).OrderBy(r => r.Target.Number).ToArray();

    private void UpdateNavigator()
    {
        if (Selected == null)
        {
            if (NavigatorRows.Length != 0) NavigatorRows = [];
            if (RelatedServices.Length != 0) RelatedServices = [];
            return;
        }

        static bool NeedsAttention(ServiceRowViewModel r) => r.HasIssue || r.Outage || r.WaitingForWorld ||
            r.Condition == ServiceCondition.Stopped;
        AttentionCount = _all.Count(NeedsAttention);
        var rows = _all.Where(r => !NeedsAttentionOnly || NeedsAttention(r))
            .OrderBy(r => r.GroupId == 0).ThenBy(r => r.GroupId).ThenBy(r => r.Target.Type)
            .ThenBy(r => r.Target.Number).ToArray();
        byte? group = null;
        foreach (var row in rows)
        {
            row.CurrentService = row == Selected;
            row.RailSection = group == row.GroupId ? null : row.ServiceGroup;
            group = row.GroupId;
        }
        if (!NavigatorRows.SequenceEqual(rows)) NavigatorRows = rows;
        var related = RelatedTo(Selected);
        RelatedHeading = Selected.IsWorld ? "Mapové služby" : "Herní svět";
        if (!RelatedServices.SequenceEqual(related)) RelatedServices = related;
    }
}

public sealed partial class Workspace
{
    [RelayCommand]
    private void SelectService(ServiceRowViewModel? row)
    {
        if (row == null || !Services.AllServices.Contains(row)) return;
        ChoosingService = false;
        InspectTarget(row.Id, expected: row.Target);
    }

    [RelayCommand]
    private void ChooseService()
    {
        if (Page == 0 && Services.Selected != null && CanNavigate)
        {
            ProgressOpen = false;
            ChoosingService = true;
        }
    }

    [RelayCommand]
    private void OpenServiceList()
    {
        ChoosingService = false;
        OpenModule(0);
    }
}
