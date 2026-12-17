using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    internal string JournalRoot { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "4OpenAdmin", "Pending");
    private ServiceOperationTracker? _tracker;

    private void ResetManagement()
    {
        CancelService();
        SubmittingService = ManagingService = ChoosingService = false;
        ClearSubmission();
        CanAudit = CanReadGame = CanReadServices = CanRead = false;
        SelectTab("");
        Operations.Bind(null, false);
        Audit.Bind(null, false);
        _tracker?.Dispose();
        _tracker = null;
    }

    private void AddResult(Guid id, string status, string detail, bool pending, ServiceActionPlan? plan = null,
        DateTimeOffset? submittedAt = null) =>
        AddResult(new HistoryRow(id, status, detail, pending, true)
        {
            TerminalAction = plan?.Action, TargetId = plan?.ServiceId ?? 0, Targets = plan?.Targets,
            SubmittedAt = submittedAt,
            TerminalDetail = status switch
            {
                "Rejected" => "Command rejected. Check permissions and service state.",
                "Unverified" => "Unable to verify. Use verify with the operation ID.",
                _ => null
            }
        });

    private void AddResult(HistoryRow row)
    {
        var index = History.ToList().FindIndex(h => h.ServiceAction && h.Id == row.Id);
        if (index >= 0)
        {
            var previous = History[index];
            row = row with
            {
                TerminalAction = row.TerminalAction ?? previous.TerminalAction,
                Targets = row.Targets ?? previous.Targets,
                TargetId = row.TargetId == 0 ? previous.TargetId : row.TargetId,
                SubmittedAt = previous.SubmittedAt ?? row.SubmittedAt
            };
        }
        UpdateSubmission(row);
        if (_tracker?.IsTracking(row.Id) == true && _session != null)
            Output.Report(row, index < 0 ? null : History[index], row.TargetId != 0 ? row.TargetId :
                row.Id == _submission ? _progressTarget?.Id ?? 0 : 0, _session.ReadMonitoring().ServerNow, _tracker.Scope(row.Id));
        if (index < 0) { History.Insert(0, row); return; }
        var old = History[index];
        if (old.Detail != row.Detail || old.Status != row.Status || old.Pending != row.Pending) History[index] = row;
    }

    private void Finish(Guid id)
    {
        try { _tracker?.Finish(id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "Místní záznam zůstal uložený. Po přihlášení znovu ověříme výsledek.";
        }
    }

    [RelayCommand]
    private Task ConfirmService() => SubmitService(null);

    private Task SubmitService(string? terminalCode) => Run(async session =>
    {
        if (terminalCode != TerminalCode || !Reviewing || ImpactChanged || _review is not { } plan || session is not IServiceManagement api) return;
        var current = _session!.ReadMonitoring();
        bool valid = Valid(current, plan);
        if (valid && Destructive)
        {
            UpdateImpact(current, plan);
            if (ImpactChanged) return;
        }
        SubmittingService = valid;
        CancelService();
        if (!valid)
        {
            if (terminalCode != null) Output.Answer("Preview invalidated. No action sent. Preview the command again.", "CANCEL");
            else Message = "Náhled již není platný.";
            return;
        }
        var id = Guid.NewGuid();
        try
        {
            if (_tracker == null) throw new IOException();
            _tracker.Register(id, current, plan.ServiceId);
            Notifications.Center.Track(NotificationKind.Operation, id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SubmittingService = false;
            if (terminalCode != null) Output.Answer("Cannot save the operation ID. No action sent.", "ERROR");
            else Message = "Nelze uložit identifikátor operace pro případ výpadku. Příkaz nebyl odeslán.";
            return;
        }
        // Keep the current workspace open. Prepare the local detail without racing the submission with a history query.
        ClearSubmission();
        _submission = id;
        _submissionTarget = plan.Targets.FirstOrDefault(t => t.ServiceId == plan.ServiceId)?.Name ?? "AutoStart";
        SelectTab("services");
        Operations.Lookup = id.ToString();
        Operations.Select(id);
        BeginProgress(id, plan, current.ServerNow);
        Output.Submit(id, plan, current.ServerNow);
        AddResult(id, "Odesílám", ActionName(plan), true, plan, current.ServerNow);
        try
        {
            var result = await api.ExecuteServiceActionAsync(new(Guid.NewGuid(), id, plan.PlanId), _stop.Token);
            if (!CanReceive(session, plan)) return;
            AddResult(id, result.State, ActionName(plan) + "   ·   načítám podrobnosti", true);
        }
        catch (ControlException ex) when (ex.Code is "Forbidden" or "PlanExpired" or "PlanConsumed" or "Busy" or "ReviewRequired"
            or "InvalidRequest" or "MonitoringStale" or "UpgradeRequired" or "OperationConflict"
            or "TargetChanged" or "InvalidPlan" or "Conflict" or "WorldUnavailable")
        {
            if (!CanReceive(session, plan)) return;
            AddResult(id, "Rejected", ReasonText(ex.Code), false);
            NotifyResult(NotificationKind.Operation, id, "Rejected", (plan.Targets.FirstOrDefault(x => x.ServiceId == plan.ServiceId)?.Name ?? "AutoStart") + "  ·  " + ReasonText(ex.Code));
            Finish(id);
        }
        catch
        {
            if (CanReceive(session, plan)) AddResult(id, "Ověřuji výsledek", "Odpověď nedorazila. Příkaz se nebude opakovat.", true);
        }
        finally { SubmittingService = false; }
    });

    private bool CanReceive(IGameAdminSession session, ServiceActionPlan plan) =>
        _session == session && session is IServiceManagement api && plan.Agent == api.ControlTarget &&
        session.Permissions.Contains("operations.read.own") && session.Permissions.Contains("services.read") &&
        (plan.Agent == null || session.Permissions.Contains("agents.read")) &&
        plan.Targets.All(t => api.AllowsServiceGroup(t.GroupId) && CanSee(_session, t.GroupId));

    private Task PollServices(IDesktopAdminSession session, MonitoringFrame frame)
    {
        UpdateElapsed(frame.ServerNow);
        if (!CanReadServices || session is not IServiceManagement api || Busy) return Task.CompletedTask;
        if (_tracker == null)
        {
            try
            {
                _tracker = new(new ServiceJournal(JournalRoot, api), api, Display,
                    id =>
                    {
                        AddResult(id, "Unverified", "Ověřte později podle ID. Příkaz se neopakuje.", false);
                        NotifyResult(NotificationKind.Operation, id, "Unverified", "Zásah služby  ·  Ověřte později podle ID.");
                    },
                    id =>
                    {
                        AddResult(id, "Rejected", ReasonText("InvalidPlan"), false);
                        NotifyResult(NotificationKind.Operation, id, "Rejected", ReasonText("InvalidPlan"));
                        Finish(id);
                    });
                foreach (var id in _tracker.Restore())
                {
                    Notifications.Center.Track(NotificationKind.Operation, id);
                    if (_submission == default)
                    {
                        _submission = id;
                        _submissionTarget = "Obnovený zásah";
                    }
                    AddResult(id, "Ověřuji výsledek", "Obnova po přihlášení", true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Message = "Místní evidence operací není dostupná.";
            }
        }
        return _tracker?.Poll(session, frame) ?? Task.CompletedTask;
    }

    private void Display(ServiceActionReport report, MonitoringFrame frame) => Display(report, frame, true);

    private void Display(ServiceActionReport report, MonitoringFrame frame, bool observe)
    {
        if (_session is not { } session || !CanReceive(session, report.Plan)) return;
        var result = report.Result;
        var id = result.OperationId;
        var plan = report.Plan;
        var targetName = plan.Targets.FirstOrDefault(t => t.ServiceId == plan.ServiceId)?.Name;
        var lines = new List<string> { ActionName(plan) + (targetName == null ? "" : $"   ·   {targetName}"),
            $"Přijato {report.AcceptedUtc.ToLocalTime():d. M. HH:mm:ss}" +
                (report.StartedUtc is { } start ? $"   ·   zahájeno {start.ToLocalTime():HH:mm:ss}" : "") };
        if (result.ReasonCode != null) lines.Add(ReasonText(result.ReasonCode));
        if (result.Setting is { } setting)
            lines.Add($"AutoStart {(setting.Enabled ? "zapnut" : "vypnut")}   ·   revize {setting.SettingsRevision}");
        if (plan.WholeGroup) lines.Add($"Plán zahrnoval {plan.Targets.Length} služeb ve skupině.");
        if (report.Steps.Length == 0 && plan.ServiceId != 0) lines.Add("Bez zaznamenaných kroků.");
        var effects = new List<HistoryEffect>();
        foreach (var step in report.Steps.Where(s => s.ServiceId != 0))
        {
            var name = plan.Targets.First(t => t.ServiceId == step.ServiceId).Name;
            string effect = step.Effect switch
            {
                "Start" => "proces spuštěn", "Stop" => "proces zastaven", "Disconnect" => "původní spojení uzavřeno",
                "Restart" => "kontejner restartován",
                "Recovery" => plan.Enabled == true ? "automatická obnova zapnutá" : "automatická obnova vypnutá",
                "Maintenance" => plan.Enabled == true ? "údržba zahájena" : "údržba ukončena",
                "EnableRestart" => "restart povolen", "DisableRestart" => "restart zakázán", _ => step.Effect
            };
            string outcome = !step.Success ? "neprovedeno" : effect + (step.Persisted switch
            {
                true => "   ·   uloženo", false => "   ·   pouze v paměti, zápis selhal", _ => ""
            });
            effects.Add(new(name, outcome, !step.Success || step.Persisted == false));
        }
        if (plan.WholeGroup && report.Steps.Length > 0)
            foreach (var target in plan.Targets.Where(t => !report.Steps.Any(s => s.ServiceId == t.ServiceId)))
                effects.Add(new(target.Name, "bez zaznamenaného kroku", true));
        var progress = ServiceReadinessEvaluator.Evaluate(report, frame, observe, _tracker?.Scope(id));
        var pending = progress.Pending;
        if (report.CompletedUtc is { } completed)
            lines.Add($"Příkaz dokončen v {completed.ToLocalTime():HH:mm:ss}.");
        if (result.State == "Accepted")
            lines.Add(report.StartedUtc == null ? $"Ve frontě do {report.ExecuteByUtc.ToLocalTime():HH:mm:ss}" : "Probíhá provedení");
        if (progress.Verification is { } evidence)
        {
            lines.Add("Příkaz byl proveden. " + VerificationText.Summary(evidence));
            foreach (var check in evidence.Checks)
                lines.Add(VerificationText.Check(check) + VerificationText.Time(check.MeasuredUtc));
        }
        else if (!observe && result.State == "Applied" && plan.Action is "Start" or "Stop" or "Restart" or "Reconnect")
            lines.Add("Historický záznam neobsahuje ověření provozu.");
        if (pending || progress.RequiresReview)
        {
            if (report.Verification == null && result.State == "Applied") _tracker?.Observe(report);
            else _tracker?.Track(id);
        }
        string summary = string.Join("\n", lines);
        lines.AddRange(effects.Select(e => $"{e.Service}   ·   {e.Outcome}"));
        var affected = report.Steps.Where(x => x.Persisted == false).Select(x => x.ServiceId).Distinct().ToArray();
        var row = new HistoryRow(id, result.State, string.Join("\n", lines), pending, true)
            { SubmittedAt = report.AcceptedUtc, TerminalAction = plan.Action, TerminalDetail = result.ReasonCode, TerminalSteps = report.Steps,
                Summary = summary, Effects = effects.ToArray(), TargetId = plan.ServiceId, Targets = plan.Targets, Progress = progress,
                FailedRestartId = affected.Length == 1 ? affected[0] : null };
        if (id == _submission)
        {
            _submissionTarget = targetName ?? "AutoStart";
            SetProgress(report, progress, frame.ServerNow);
        }
        AddResult(row);
        Operations.ShowTargets(row);
        if (pending && frame.ServerNow - report.AcceptedUtc >= TimeSpan.FromSeconds(15))
            NotifyResult(NotificationKind.Operation, id, "Verifying", $"{targetName}   ·   {ProgressMessage(progress)}");
        if (!pending)
        {
            bool restartFailed = result.ReasonCode == "RestartNotPersisted" || report.Steps.Any(x => x.Persisted == false);
            var subject = targetName ?? "AutoStart";
            var context = result.ReasonCode is "ReviewRequired" or "ManuallyReviewed"
                ? $"{subject}   ·   {ReasonText(result.ReasonCode)}"
                : progress.Verification is { } verified
                ? $"{subject}   ·   {VerificationText.Summary(verified)}"
                : result.State == "Unknown"
                ? $"{subject}   ·   Před dalším pokynem ověřte aktuální stav. Příkaz se nebude opakovat."
                : result.ReasonCode is { } code && ReasonText(code) != code
                    ? $"{subject}   ·   {ReasonText(code)}"
                    : $"{subject}   ·   V detailu zásahu zkontrolujte jednotlivé kroky.";
            if (restartFailed)
            {
                var stopped = report.Steps.Any(x => x is { Effect: "Stop", Success: true } && x.ServiceId == plan.ServiceId);
                var outcome = stopped ? $"Proces {subject} byl zastaven." : $"Zásah u služby {subject} vyžaduje kontrolu.";
                var member = affected.Length == 1 ? plan.Targets.FirstOrDefault(x => x.ServiceId == affected[0])?.Name : null;
                context = member != null
                    ? $"{outcome} U služby {member} zkontrolujte aktuální nastavení restartu."
                    : $"{outcome} V detailu zásahu zkontrolujte, kde je třeba znovu uložit restart.";
            }
            NotifyResult(NotificationKind.Operation, id, row.DisplayState, context, restartFailed);
            if (!progress.RequiresReview) Finish(id);
        }
    }

    internal static string ReasonText(string reason) => reason switch
    {
        "NotStopped" => "Proces už běží nebo je služba stále připojená. Ověřte její stav.",
        "NotManaged" => "Proces spravuje jiný systém. Ověřte ho přímo na serveru.",
        "Unchanged" => "Toto nastavení už platí. Není potřeba další zásah.",
        "DependencyUnavailable" => "Orchestrator nemohl požadavek dokončit. Ověřte dostupnost serveru.",
        "WorldUnavailable" => "Nejdříve ověřte, že běží World příslušného serveru.",
        "Conflict" => "Identifikátor už patří jinému zásahu. Ověřte výsledek v historii.",
        "TargetChanged" => "Změnil se cíl, stav služby nebo dopad na hráče. Vytvořte nový náhled.",
        "VersionConflict" => "Nastavení změnil jiný operátor. Vytvořte nový náhled.",
        "PlanExpired" => "Platnost pokynu skončila.", "PlanConsumed" => "Náhled byl již použit.",
        "Busy" => "Probíhá jiná operace. Zkuste to později.",
        "ManuallyReviewed" => "Správce po kontrole uvolnil rezervaci. Původní výsledek zůstává neověřený.",
        "ReviewRequired" => "Předchozí zásah má nejistý výsledek. Správce musí ověřit stav služby a uvolnit rezervaci na serveru.",
        "InvalidPlan" or "ReservationMismatch" => "Server zastavil zásah před provedením. Zkontrolujte historii a připravte nový náhled.",
        "Forbidden" => "Chybí oprávnění k této akci nebo skupině.",
        "RestartNotPersisted" => "Při tomto zásahu se nepodařilo uložit nastavení restartu.",
        "WorldRestartDisabled" => "Nejdříve obnovte automatický restart Worldu v této skupině.",
        "UnverifiedProcess" => "Orchestrator nemohl ověřit identitu procesu.",
        "NoConnection" => "Služba nemá aktivní spojení.",
        "MonitoringStale" => "Čekáme na aktuální snímek Orchestratoru.",
        "CheckService" or "Unconfirmed" => "Výsledek není jistý. Zkontrolujte službu. Příkaz se neopakuje.",
        "ServiceUnavailableOrUnchanged" => "Příkaz se nepodařilo provést.",
        _ => reason
    };
}
