using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed record ServiceIssue(ServiceProblem Problem, string Title, string Next, bool Dependencies = false, string? ActionLabel = null)
{
    public int Priority => Problem.Priority;
    public string Summary => Title + ". " + Next;

    internal static ServiceIssue Describe(ServiceProblem problem, MonitoringFrame frame, Service service,
        ServiceHealth health, IReadOnlyList<string>? permissions)
    {
        bool Allowed(string permission) => permissions == null ||
            permissions.Contains("operations.read.own") && permissions.Contains(permission);
        var binding = ServiceBinding.Resolve(service);
        var repair = binding.Supports("RestartPolicy") && Allowed("services.restart-policy.write") &&
            service is { RestartEnabled: not null, RestartPersisted: false };
        var name = problem.RelatedServiceId is { } id ? frame.Services.GetValueOrDefault(id)?.Name ?? $"služba #{id}" : "";
        var kind = service.TypeId switch { 2 => "Login", 3 => "World", 4 => "Map", 5 => "Patch", 7 => "TLog", _ => service.Name };
        return problem.Code switch
        {
            ServiceIssueCode.AgentUnavailable => new(problem,
                health.Response == ServiceResponse.Healthy ? $"{kind} odpovídá, proces nelze ověřit" : $"Stav služby {kind} nelze ověřit",
                frame.AgentFor(service)?.Link switch
                {
                    AgentLink.Revoked => $"Ověřte schválení certifikátu instance {service.HostLabel}.",
                    AgentLink.Unverified => "Zkontrolujte dostupnost registru instancí v Orchestratoru.",
                    AgentLink.Live => $"Agent je připojen. Prověřte čtení stavu kontejneru v instanci {service.HostLabel}.",
                    AgentLink.Synchronizing => "Čekáme na první měření agenta.",
                    _ => $"Ověřte připojení agenta v instanci {service.HostLabel}."
                }),
            ServiceIssueCode.AgentStopped when service.Automation is { Recovery: true } rule =>
                new(problem, $"{kind} je zastavený", AutomationText.Describe(rule)),
            ServiceIssueCode.AgentStopped => new(problem, $"Kontejner {kind} je zastavený",
                $"Ověřte plán odstávky v instanci {service.HostLabel}."),
            ServiceIssueCode.Disconnected => new(problem, "Spojení přerušeno", health.Process == ServiceStatus.Running
                ? "Proces běží. Zkontrolujte síť a protokol služby."
                : "Ověřte běh služby na serveru a dostupnost sítě.", ActionLabel: "Prověřit spojení"),
            ServiceIssueCode.Timeout => new(problem, "Přes minutu bez odpovědi", !binding.Supports("Reconnect")
                ? $"Zkontrolujte vytížení instance {service.HostLabel} a spojení služby s Orchestratorem."
                : Allowed("services.reconnect") && service.LinkGeneration > 0
                ? "Zkontrolujte vytížení serveru a zkuste obnovit spojení."
                : "Zkontrolujte vytížení serveru a požádejte správce o obnovení spojení.", ActionLabel: "Prověřit spojení"),
            ServiceIssueCode.ConnectedWhileStopped => new(problem, "Zastavený proces má aktivní spojení",
                "Před spuštěním ověřte, který proces je připojený."),
            ServiceIssueCode.Cycle => new(problem, "Služby čekají jedna na druhou",
                "Upravte pořadí spouštění v konfiguraci Orchestratoru.", true),
            ServiceIssueCode.UnverifiedProcess => new(problem, "Stav procesu není známý", "Před zásahem ověřte proces na serveru."),
            ServiceIssueCode.MissingDependency => new(problem, $"Chybí {name}", "Ověřte ID závislosti v konfiguraci Orchestratoru.", true),
            ServiceIssueCode.RegistrationMissing => new(problem, $"{name} neeviduje Mapu",
                "Ověřte spojení Mapy s Worldem a číslo instance.", true, "Ověřit registraci"),
            ServiceIssueCode.Conflict => new(problem, $"Konflikt se službou {name}", "Ověřte, která služba má běžet.", true),
            ServiceIssueCode.Dependency => new(problem, $"Závislost {name} není připravená",
                "V závislostech otevřete tuto službu a prověřte její stav.", true),
            ServiceIssueCode.RestartNotSaved => new(problem, "Nastavení restartu se neuložilo", repair
                ? "Před restartem Orchestratoru zvolte „Opravit uložení restartu“."
                : "Požádejte správce, aby znovu uložil nastavení restartu.", ActionLabel: repair ? "Přejít k opravě" : null),
            ServiceIssueCode.ContainerStopped => new(problem, "Kontejner je zastavený", binding.Supports("Start") && Allowed("services.start")
                ? "Ověřte plán odstávky. Službu lze spustit v detailu."
                : "Ověřte plán odstávky u správce služby."),
            ServiceIssueCode.WorldRestartDisabled => new(problem, "World má zakázaný restart",
                "Před spuštěním ověřte plán odstávky celé skupiny.", true),
            ServiceIssueCode.ProcessStopped => new(problem, "Proces je zastavený", frame.AutoStart.Enabled
                ? "Ověřte plán odstávky a poslední pokus o spuštění."
                : "AutoStart je vypnutý. Ověřte, zda má služba běžet."),
            ServiceIssueCode.OptionalDependency => new(problem, $"Omezený provoz bez {name}", "Prověřte volitelnou službu.", true),
            _ => throw new ArgumentOutOfRangeException(nameof(problem))
        };
    }
}

public sealed partial class ServiceRowViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasIssue)), NotifyPropertyChangedFor(nameof(VisibleStatus)),
        NotifyPropertyChangedFor(nameof(Normal)), NotifyPropertyChangedFor(nameof(DetailTitle)), NotifyPropertyChangedFor(nameof(RepairIsPrimary))]
    private ServiceIssue? issue;
    [ObservableProperty] private ServiceIssue[] additionalIssues = [];
    [ObservableProperty] private string otherIssues = "";
    internal ServiceIssue[] Issues { get; private set; } = [];
    internal string LastLiveProblems { get; private set; } = "";

    private void UpdateIssues(MonitoringFrame frame, Service service, IReadOnlyList<string>? permissions)
    {
        var problems = ServiceIssueEvaluator.Evaluate(frame, service, Health);
        var mismatch = ComparePlayers(frame, service);
        var list = problems.Select(problem => ServiceIssue.Describe(problem, frame, service, Health, permissions));
        if (mismatch != null) list = list.Append(mismatch);
        var sorted = list.DistinctBy(item => item.Problem).OrderBy(item => item.Priority)
            .ThenBy(item => item.Problem.RelatedServiceId).ToArray();
        if (frame.Source == MonitoringSource.Live)
            LastLiveProblems = string.Join(" ", sorted.Select(item => item.Summary));
        if (Issues.SequenceEqual(sorted)) return;
        Issues = sorted;
        Issue = sorted.FirstOrDefault();
        AdditionalIssues = sorted.Length > 1 ? sorted[1..] : [];
        OtherIssues = AdditionalIssues.Length switch
        {
            0 => "",
            1 => "Také hlášeno · " + AdditionalIssues[0].Title,
            _ => $"Další problémy služby · {AdditionalIssues.Length}"
        };
    }
    public bool RepairIsPrimary => Issue?.Problem.Code == ServiceIssueCode.RestartNotSaved;
    public bool HasIssue => Issue != null;
    public bool Normal => Good && !HasIssue;
    public string VisibleStatus => Good && HasIssue ? "Ke kontrole" : Status;
    public string DetailTitle => Issue?.Title ?? Status;
}

public sealed partial class ServicesViewModel
{
    [ObservableProperty] private ServiceRowViewModel? priorityService;
    [ObservableProperty] private string priorityTitle = "", actionCount = "";
    [ObservableProperty] private string priorityAction = "";

    [ObservableProperty] private bool showPriority, combinedRestart;
    private uint? _reportedRestart;

    internal void MatchRestart(uint? serviceId)
    {
        _reportedRestart = serviceId;
        CombinedRestart = PriorityService is { RepairIsPrimary: true } row && row.Id == serviceId &&
            _frame?.Services.GetValueOrDefault(row.Id)?.RestartPersisted == false;
        ShowPriority = PriorityService != null && !CombinedRestart;
    }

    private void RefreshPriority()
    {
        var issues = _all.Where(x => x.HasIssue).ToArray();
        PriorityService = issues.MinBy(x => x.Issue!.Priority);
        MatchRestart(_reportedRestart);
        PriorityAction = PriorityService?.Issue?.ActionLabel ??
            (PriorityService?.Issue?.Dependencies == true ? "Prověřit vazbu" : "Otevřít službu");
        PriorityTitle = PriorityService is { } row ? $"{row.Name}   ·   {row.ShortGroup}   ·   {row.Issue!.Title}" : "";
        ActionCount = issues.Length > 1 ? $"Vše k řešení ({issues.Length})" : "";
    }

    [RelayCommand]
    private void OpenPriority()
    {
        if (_frame == null || PriorityService is not { Issue: { } issue } row) return;
        if (Selected != row && !Inspect(row.Id, _frame.Cursor.ServerEpoch)) return;
        DetailTab = issue.Dependencies ? "policy" : "overview";
    }

    [RelayCommand]
    private void AllIssues() => Scope("attention");
}

public sealed partial class Workspace
{
    [ObservableProperty] private NotificationEntry? operationWarning;
    [ObservableProperty] private string submissionText = "";
    private Guid _submission;
    private string _submissionTarget = "";
    private long _hideSubmission;

    private void ClearSubmission()
    {
        _submission = default;
        _submissionTarget = SubmissionText = "";
        _hideSubmission = 0;
    }

    private void UpdateSubmission(HistoryRow row)
    {
        if (row.Id != _submission) return;
        if (row.Pending)
        {
            SubmissionText = _submissionTarget + "   ·   " + (row.Status switch
            {
                "Odesílám" => "Odesílám zásah…",
                "Ověřuji výsledek" => "Odpověď nedorazila. Ověřuji výsledek bez opakování příkazu.",
                "Applied" => "Ověřuji výsledek zásahu…",
                _ => "Čekám na dokončení zásahu…"
            });
        }
        else if (row.Status == "Applied")
        {
            SubmissionText = _submissionTarget + "   ·   Zásah byl dokončen.";
            _hideSubmission = Environment.TickCount64 + 6000;
        }
        else ClearSubmission();
    }

    [RelayCommand]
    private void OpenSubmission()
    {
        if (_submission == default || !ShowServiceResult(_submission)) return;
        _openingResult = true;
        try { Page = 3; }
        finally { _openingResult = false; }
    }

    private void RefreshOperationWarning()
    {
        OperationWarning = Notifications.Center.Entries.FirstOrDefault(n =>
            n.Kind == NotificationKind.Operation && n.Unread && !n.Resolved);
        Services.MatchRestart(OperationWarning is { } warning
            ? History.FirstOrDefault(x => x.ServiceAction && x.Id == warning.OperationId)?.FailedRestartId : null);
        if (OperationWarning?.OperationId == _submission) ClearSubmission();
    }

    [RelayCommand]
    private void OpenOperationWarning()
    {
        if (OperationWarning is { } entry && NavigateNotification(entry))
            Notifications.Center.Read(entry.Id);
    }

    [RelayCommand] private void DismissServiceMessage() => Message = "";
}
