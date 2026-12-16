using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed record ProgressStep(string Label, string Time, bool Done, bool Attention = false);

internal static class VerificationText
{
    internal static string Time(DateTimeOffset? at) => at == null ? "" : $"   ·   {at.Value.ToLocalTime():HH:mm:ss}";

    internal static string Check(ServiceVerificationCheck check, bool includeName = true)
    {
        bool ok = check.State == VerificationState.Confirmed;
        return check.Kind switch
        {
            VerificationKind.Identity => "Změnila se identita služby nebo Orchestrátoru",
            VerificationKind.Process => ok ? "Agent potvrdil stav procesu" : "Ověření procesu u agenta",
            VerificationKind.Response when check.State == VerificationState.Unavailable => "Kontrola odezvy CT není nastavená",
            VerificationKind.Response => ok ? "Nové spojení odpovědělo" : "Odpověď služby z nového spojení",
            _ => (includeName ? check.Name + "   ·   " : "") + (ok ? "registrace potvrzena" :
                check.State == VerificationState.Missing ? "chybí nová registrace" : "ověření registrace ve světě")
        };
    }

    internal static string Summary(ServiceVerificationResult check) => check.Readiness switch
    {
        ServiceReadiness.Pending when check.Checks.Any(s => s.Kind == VerificationKind.Registration) =>
            "Čekáme na potvrzení registrace v herním světě.",
        ServiceReadiness.Pending when check.Checks.Any(s => s.Kind == VerificationKind.Response) =>
            "Čekáme na odpověď služby z nového spojení.",
        ServiceReadiness.Pending => "Ověřujeme stav procesu u agenta.",
        ServiceReadiness.ProcessOnly => "Proces běží. Kontrola odezvy služby není nastavená.",
        ServiceReadiness.Ready => "Služba odpovídá. Všechny požadované kontroly prošly.",
        ServiceReadiness.Stopped => "Zastavení procesu bylo ověřeno.",
        ServiceReadiness.Degraded => "Služba odpovídá, ale chybí registrace v herním světě. Zkontrolujte závislosti.",
        _ when check.Checks.Any(s => s.Kind == VerificationKind.Identity) =>
            "Změnil se cíl nebo relace Orchestrátoru. Ověřte aktuální stav služby.",
        _ => "Provoz se nepodařilo ověřit. Zkontrolujte poslední měření a spojení služby."
    };
}

public sealed partial class Workspace
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowSubmissionBanner)), NotifyPropertyChangedFor(nameof(ShowWarningBanner))]
    private bool progressOpen;
    [ObservableProperty] private bool progressPending, progressAttention, progressDependencies;
    [ObservableProperty] private string progressScope = "", progressTitle = "", progressStatus = "", progressDetail = "", progressElapsed = "";
    [ObservableProperty] private ProgressStep[] progressSteps = [];
    private DateTimeOffset? _progressSince;
    private ServiceTarget? _progressTarget;
    private Guid? _progressRegistration;

    private string ProgressHeading(ServiceActionPlan plan)
    {
        var label = plan.Action switch
        {
            "Restart" => "Restart", "Stop" => "Zastavení", "Start" => "Spuštění", "Reconnect" => "Obnovení spojení",
            _ => ActionName(plan).TrimEnd('…')
        };
        return label + "   ·   " + _submissionTarget;
    }

    private static string ProgressMessage(ServiceOperationProgress p) => p.Verification is { } check
        ? VerificationText.Summary(check) : p.CommandState switch
        {
            "Accepted" when p.StartedUtc == null => "Orchestrátor zařadil příkaz do fronty.",
            "Accepted" => "Čekáme na výsledek příkazu.",
            "Applied" => "Změna byla provedena.",
            "Unknown" => "Před další akcí ověřte původní zásah. Příkaz se nebude opakovat.",
            _ => "Podrobnosti najdete v záznamu zásahu."
        };

    private void BeginProgress(Guid id, ServiceActionPlan plan, DateTimeOffset now)
    {
        if (_submission != id) return;
        _progressSince = now;
        _progressTarget = plan.ServiceId == 0 ? null : ActionTarget?.Target;
        _progressRegistration = plan.Agent == null ? null : plan.Targets.FirstOrDefault(t => t.ServiceId == plan.ServiceId)?.Lifecycle;
        ProgressTitle = ProgressHeading(plan);
        ProgressScope = plan.ServiceId == 0 || ActionTarget == null ? EnvironmentLabel :
            $"{EnvironmentLabel}   /   {ActionTarget.ServiceGroup}";
        ProgressStatus = "Odesíláme požadavek";
        ProgressDetail = "Čekáme na přijetí příkazu Orchestrátorem.";
        ProgressSteps = [new("Přijetí požadavku", "", false)];
        ProgressAttention = ProgressDependencies = false;
        ProgressPending = true;
        // The console already follows each step. Leave its output readable.
        ProgressOpen = Page != 8;
        UpdateElapsed(now);
    }

    private void SetProgress(ServiceActionReport report, ServiceOperationProgress progress, DateTimeOffset now)
    {
        var plan = report.Plan;
        var check = progress.Verification;
        _progressSince = report.AcceptedUtc;
        ProgressTitle = ProgressHeading(plan);
        if (_progressTarget == null && plan.Agent != null && _session?.ReadMonitoring().Services.GetValueOrDefault(plan.ServiceId) is { } service &&
            service.Binding?.NodeId == plan.Agent.NodeId && plan.Targets.FirstOrDefault(t => t.ServiceId == plan.ServiceId) is { } target &&
            service.Binding.RegisteredId == target.Lifecycle && service.GroupId == target.GroupId)
        {
            _progressTarget = ServiceTarget.From(service);
            _progressRegistration = target.Lifecycle;
        }
        if (ProgressScope.Length == 0)
        {
            var group = plan.Targets.FirstOrDefault(t => t.ServiceId == plan.ServiceId)?.GroupId;
            ProgressScope = group == null ? EnvironmentLabel :
                $"{EnvironmentLabel}   /   " + (group == 0 ? "Společné služby" :
                    _session?.ReadMonitoring().Groups.GetValueOrDefault(group.Value) ?? $"Skupina {group}");
        }
        ProgressPending = progress.Pending;
        ProgressAttention = progress.RequiresAttention;
        ProgressStatus = progress.RequiresReview ? "Vyžaduje kontrolu" :
            check?.Readiness == ServiceReadiness.Unverified ? "Provoz neověřen" :
            HistoryRow.Describe(check?.Readiness.ToString() ?? progress.CommandState);
        ProgressDetail = report.Result.ReasonCode is { } code ? ReasonText(code) : ProgressMessage(progress);
        var steps = new List<ProgressStep>();
        static string At(DateTimeOffset? at) => at?.ToLocalTime().ToString("HH:mm:ss") ?? "";
        steps.Add(new("Požadavek přijat", At(report.AcceptedUtc), true));
        if (plan.Agent != null && plan.Action is "Start" or "Stop" or "Restart")
            steps.Add(new("Předání příkazu agentovi", At(report.StartedUtc), report.StartedUtc != null,
                !progress.Pending && report.StartedUtc == null));
        bool success = progress.CommandState == "Applied";
        steps.Add(new(success ? "Příkaz proveden" : progress.Pending ? "Provedení příkazu" : ProgressStatus,
            At(report.CompletedUtc), success, !success && !progress.Pending));
        foreach (var item in check?.Checks ?? [])
            steps.Add(new(VerificationText.Check(item), At(item.MeasuredUtc), item.State == VerificationState.Confirmed,
                !progress.Pending && item.State != VerificationState.Confirmed));
        if (!ProgressSteps.SequenceEqual(steps)) ProgressSteps = [.. steps];
        ProgressDependencies = check?.Readiness == ServiceReadiness.Degraded && _progressTarget != null;
        if (!progress.Pending) ProgressElapsed = check != null ? $"Ověření {At(check.EvaluatedAt)}" : "";
        else UpdateElapsed(now);
    }

    private void UpdateElapsed(DateTimeOffset now)
    {
        if (!ProgressPending || _progressSince == null) return;
        var duration = now - _progressSince.Value;
        if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;
        ProgressElapsed = $"Uplynulo {(int)duration.TotalMinutes}:{duration.Seconds:00}";
    }

    [RelayCommand]
    private void HideProgress() => ProgressOpen = false;

    [RelayCommand]
    private void ShowProgress()
    {
        if (PanelOpen || !CanReadServices || _submission == default) return;
        if (ProgressTitle.Length == 0) { OpenSubmission(); return; }
        Notifications.IsOpen = false;
        ProgressOpen = true;
    }

    [RelayCommand]
    private void ShowProgressDependencies()
    {
        ProgressOpen = false;
        if (_progressTarget is not { } target ||
            _progressRegistration != null && _session?.ReadMonitoring().Services.GetValueOrDefault(target.Id)?.Binding?.RegisteredId != _progressRegistration ||
            !InspectTarget(target.Id, "policy", target))
            Message = "Původní služba již není dostupná v této relaci.";
    }
}
