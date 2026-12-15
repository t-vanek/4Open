using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Control.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed record ServiceIssue(string Title, string Next, int Priority, bool Dependencies = false, string? ActionLabel = null)
{
    public bool Urgent => Priority <= 2;
    public string Summary => Title + ". " + Next;

    internal static ServiceIssue? Find(MonitoringFrame frame, Service service, ServiceHealth health, ServiceAdvice? advice, IReadOnlyList<string>? permissions)
    {
        if (frame.Source != MonitoringSource.Live) return null;
        bool Allowed(string permission) => permissions == null || permissions.Contains("operations.read.own") && permissions.Contains(permission);
        if (service.RestartPersisted == false || advice?.Reason == PolicyReason.RestartNotSaved)
        {
            bool canRepair = Allowed("services.restart-policy.write") &&
                service is { ControlMode: "Managed", RestartEnabled: not null, RestartPersisted: false };
            return new("Nastavení restartu se neuložilo", canRepair
                ? "Před restartem TControlu zvolte „Opravit uložení restartu“."
                : "Požádejte správce, aby znovu uložil nastavení restartu.", 1,
                ActionLabel: canRepair ? "Přejít k opravě" : null);
        }
        if (advice?.Reason == PolicyReason.InProgress) return null;
        if (health.Process == ServiceStatus.Stopped && service.LinkState == "Connected")
            return new("Zastavený proces má aktivní spojení", "Před spuštěním ověřte, který proces je připojený.", 1);
        if (health.Process is ServiceStatus.Running or ServiceStatus.Unmanaged)
        {
            if (health.Response == ServiceResponse.Disconnected)
                return new("Spojení přerušeno", health.Process == ServiceStatus.Running
                    ? "Proces běží. Zkontrolujte síť a protokol služby."
                    : "Ověřte běh služby na serveru a dostupnost sítě.", 2);
            if (health.Response == ServiceResponse.Timeout)
                return new("Přes minutu bez odpovědi", Allowed("services.reconnect") && service.LinkGeneration > 0
                    ? "Zkontrolujte vytížení serveru a zkuste obnovit spojení."
                    : "Zkontrolujte vytížení serveru a požádejte správce o obnovení spojení.", 2);
        }
        if (advice?.Reason is PolicyReason.Maintenance or PolicyReason.Cooldown) return null;
        if (advice?.Reason == PolicyReason.Cycle)
            return new("Služby čekají jedna na druhou", "Upravte pořadí spouštění v konfiguraci TControlu.", 3, true);
        if (advice?.Reason == PolicyReason.UnverifiedProcess)
            return new("Stav procesu není známý", "Před zásahem ověřte proces na serveru.", 3);

        string Name(uint id) => frame.Services.GetValueOrDefault(id)?.Name ?? $"služba #{id}";
        var checks = advice?.Checks ?? [];
        var failure = checks.FirstOrDefault(c => c.Kind is not (DependencyKind.Wants or DependencyKind.StopWith
            or DependencyKind.WorldRestart) && c.State is CheckState.Unmet or CheckState.Missing or CheckState.Cycle);
        if (failure != null)
        {
            var name = Name(failure.TargetId);
            if (failure.State == CheckState.Missing)
                return new($"Chybí {name}", "Ověřte ID závislosti v konfiguraci TControlu.", 3, true);
            if (failure.Kind == DependencyKind.ConflictsWith)
                return new($"Konflikt se službou {name}", "Ověřte, která služba má běžet.", 3, true);
            return new($"Závislost {name} není připravená", "V závislostech otevřete tuto službu a prověřte její stav.", 4, true);
        }
        if (health.Process == ServiceStatus.Stopped)
        {
            if (service.ControlMode == "Docker")
                return new("Kontejner je zastavený", Allowed("services.start")
                    ? "Ověřte plán odstávky. Službu lze spustit v detailu."
                    : "Ověřte plán odstávky u správce služby.", 4);
            if (advice?.Recommendation is Recommendation.Wait or Recommendation.WouldStart) return null;
            if (advice?.Reason == PolicyReason.WorldRestartDisabled)
                return new("World má zakázaný restart", "Před spuštěním ověřte plán odstávky celé skupiny.", 4, true);
            if (service.RestartEnabled == false) return null;
            return new("Proces je zastavený", frame.AutoStart.Enabled
                ? "Ověřte plán odstávky a poslední pokus o spuštění."
                : "AutoStart je vypnutý. Ověřte, zda má služba běžet.", 4);
        }
        if (checks.FirstOrDefault(c => c.Kind == DependencyKind.Wants && c.State is CheckState.Missing or CheckState.Unmet) is { } optional)
            return new($"Omezený provoz bez {Name(optional.TargetId)}", "Prověřte volitelnou službu.", 5, true);
        return null;
    }
}

public sealed partial class ServiceRowViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasIssue)), NotifyPropertyChangedFor(nameof(VisibleStatus)),
        NotifyPropertyChangedFor(nameof(Normal)), NotifyPropertyChangedFor(nameof(DetailTitle))]
    private ServiceIssue? issue;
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
        CombinedRestart = PriorityService is { } row && row.Id == serviceId &&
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
