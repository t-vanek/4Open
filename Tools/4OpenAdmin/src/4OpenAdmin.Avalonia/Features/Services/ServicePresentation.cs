using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public enum ServiceCondition { Outage, Intervention, Limited, Starting, Stopping, Recovering, Stopped, Paused, Unknown, Running, Maintenance }

public sealed record ServiceEvent(string Time, string Title, string Detail, ServiceCondition Condition)
{
    public bool Outage => Condition == ServiceCondition.Outage;
    public bool Running => Condition == ServiceCondition.Running;
}

public sealed partial class ServiceRowViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StateLabel)), NotifyPropertyChangedFor(nameof(Operational)),
        NotifyPropertyChangedFor(nameof(Outage)), NotifyPropertyChangedFor(nameof(Transition)),
        NotifyPropertyChangedFor(nameof(Caution))]
    private ServiceCondition condition = ServiceCondition.Unknown;
    [ObservableProperty] private string subtitle = "", stateExplanation = "", shortGroup = "";
    [ObservableProperty] private ServiceEvent[] timeline = [];
    [ObservableProperty] private bool genericIcon;
    // Keep filters stable on stale frames without presenting the last known state as live.
    internal ServiceCondition LastLiveCondition { get; private set; } = ServiceCondition.Unknown;
    internal string LastLiveLabel { get; private set; } = "Neověřeno";
    internal string LastLiveStatus { get; private set; } = "Neověřeno";
    internal ServiceIssue? LastLiveIssue { get; private set; }
    public bool Operational => Condition == ServiceCondition.Running;
    public bool Outage => Condition == ServiceCondition.Outage;
    public bool Transition => Condition is ServiceCondition.Starting or ServiceCondition.Stopping or ServiceCondition.Recovering;
    public bool Caution => Condition is ServiceCondition.Limited or ServiceCondition.Intervention;
    public string StateLabel => Condition switch
    {
        ServiceCondition.Outage => "Výpadek",
        ServiceCondition.Intervention => "Vyžaduje zásah",
        ServiceCondition.Limited => "Omezený provoz",
        ServiceCondition.Starting => "Spouštění",
        ServiceCondition.Stopping => "Zastavování",
        ServiceCondition.Recovering => "Obnovování",
        ServiceCondition.Stopped => "Zastaveno",
        ServiceCondition.Paused => "Pozastaveno",
        ServiceCondition.Running => "V provozu",
        ServiceCondition.Maintenance => "Údržba",
        _ => "Neověřeno"
    };

    private (ServiceCondition State, string Description) Classify(Service service)
    {
        if (Issue?.Problem.Code == ServiceIssueCode.AgentUnavailable)
            return (Health.Response == ServiceResponse.Healthy ? ServiceCondition.Limited : ServiceCondition.Unknown, Issue.Title);
        // A simulated rule alone cannot prove a game outage or a maintenance window.
        if (Health.Process == ServiceStatus.Stopped && service.LinkState == "Connected")
            return (ServiceCondition.Intervention, "Proces je zastavený, ale spojení trvá.");
        if (service.Automation is { Maintenance: true } && !HasIssue)
            return (ServiceCondition.Maintenance, Health.Process == ServiceStatus.Stopped
                ? "Proces je během údržby zastavený. Službu můžete spustit ručně."
                : Health.Response == ServiceResponse.Healthy
                    ? "Proces běží a služba odpovídá. Během údržby zůstává k dispozici ruční ovládání."
                    : "Proces běží. Odezva služby není ověřená. Během údržby můžete službu ovládat ručně.");
        if (Health.Process == ServiceStatus.Stopping) return (ServiceCondition.Stopping, "Čekáme na ukončení procesu.");
        if (Health.Process is ServiceStatus.Starting or ServiceStatus.Resuming)
            return (ServiceCondition.Starting, "Čekáme na dokončení startu služby.");
        if (Health.Process == ServiceStatus.Stopped)
            return (ServiceCondition.Stopped, "Proces neběží.");
        if (Health.Process is ServiceStatus.Paused or ServiceStatus.Pausing)
            return (ServiceCondition.Paused, "Proces je pozastavený.");
        if (Health.Response is ServiceResponse.Disconnected or ServiceResponse.Timeout)
            return (ServiceCondition.Outage, Disconnected ? "Orchestrator ztratil spojení se službou." : "Služba přes minutu neodpovídá.");
        if (HasIssue)
            return (Issue!.Dependencies ? ServiceCondition.Limited : ServiceCondition.Intervention, Issue.Title);
        if (Health.Response == ServiceResponse.Waiting)
            return (service.LinkGeneration > 1 ? ServiceCondition.Recovering : ServiceCondition.Starting,
                "Spojení je navázané. Čekáme na první odpověď.");
        return Health.Response == ServiceResponse.Healthy
            ? (ServiceCondition.Running, "Služba odpovídá na kontrolní dotazy.")
            : (ServiceCondition.Unknown, "Z aktuálního spojení chybí ověřená odpověď.");
    }

    private void Present(MonitoringFrame frame, Service service)
    {
        ShortGroup = frame.Groups.GetValueOrDefault(GroupId, $"Skupina {GroupId}");
        GenericIcon = !IsWorld && !IsRelay && !IsMap && !IsLogin && !IsPatch && !IsLog;
        Subtitle = AdditionalIssues.Length > 0 ? $"{Issue!.Title}  ·  +{AdditionalIssues.Length}" :
            Issue?.Title ?? Traffic ?? (frame.Machines.ContainsKey(service.MachineId) || !string.IsNullOrEmpty(service.HostLabel)
                ? Machine : ShortGroup);
        if (frame.Source != MonitoringSource.Live)
        {
            Condition = ServiceCondition.Unknown;
            StateExplanation = "Zobrazené údaje jsou z posledního dostupného měření.";
            return;
        }
        (Condition, StateExplanation) = Classify(service);
        StateExplanation = Issue?.Title ?? StateExplanation;
        LastLiveCondition = Condition;
        LastLiveLabel = StateLabel;
        LastLiveStatus = Status;
        LastLiveIssue = Issue;
        var last = Timeline.FirstOrDefault();
        if (last?.Title == StateLabel && last.Detail == StateExplanation) return;
        Timeline = [new(frame.CapturedAt.ToLocalTime().ToString("d. M. HH:mm:ss"), StateLabel, StateExplanation, Condition),
            .. Timeline.Take(29)];
    }
}

public sealed partial class ServicesViewModel
{
    [ObservableProperty] private bool onlyRunning, onlyOutages;
    [ObservableProperty] private int totalCount, runningCount, outageCount, issueCount;
    [ObservableProperty] private string runningText = "—", outageText = "—", issueText = "—";
    public bool TimelineTab => DetailTab == "history";

    private void Summarize()
    {
        TotalCount = _all.Length;
        RunningCount = _all.Count(x => x.Operational);
        OutageCount = _all.Count(x => x.Outage);
        IssueCount = _all.Count(x => x.HasIssue);
        RunningText = Live ? RunningCount.ToString() : "—";
        OutageText = Live ? OutageCount.ToString() : "—";
        IssueText = Live ? IssueCount.ToString() : "—";
    }

    partial void OnOnlyRunningChanged(bool value) { OnPropertyChanged(nameof(ShowingAll)); Filter(); }
    partial void OnOnlyOutagesChanged(bool value) { OnPropertyChanged(nameof(ShowingAll)); Filter(); }

    // The counters describe the entire environment, including rows hidden by a text search.
    [RelayCommand]
    private void Scope(string mode)
    {
        if (mode != "all" && !Live) return;
        if (Inspecting) CloseDetail();
        Topology = false;
        Reset();
        switch (mode)
        {
            case "running": OnlyRunning = true; break;
            case "outages": OnlyOutages = true; break;
            case "attention": OnlyProblems = true; break;
        }
    }

    [RelayCommand]
    private void InspectRow(uint id)
    {
        if (_frame == null || !_byId.TryGetValue(id, out var row)) return;
        ListSelection = row;
        DetailTab = row.Issue?.Dependencies == true ? "policy" : "overview";
    }
}
