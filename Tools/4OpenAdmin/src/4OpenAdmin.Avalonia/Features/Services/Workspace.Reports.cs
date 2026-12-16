using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    internal string JournalRoot { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "4OpenAdmin", "Pending");
    private OperationTracker? _tracker;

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

    private void AddResult(Guid id, string status, string detail, bool pending) =>
        AddResult(new HistoryRow(id, status, detail, pending, true));

    private void AddResult(HistoryRow row)
    {
        UpdateSubmission(row);
        var index = History.ToList().FindIndex(h => h.ServiceAction && h.Id == row.Id);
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
    private Task ConfirmService() => Run(async session =>
    {
        if (!Reviewing || ImpactChanged || _review is not { } plan || session is not IServiceManagement api) return;
        var current = _session!.ReadMonitoring();
        bool valid = Valid(current, plan);
        if (valid && Destructive)
        {
            UpdateImpact(current, plan);
            if (ImpactChanged) return;
        }
        SubmittingService = valid;
        CancelService();
        if (!valid) { Message = "Náhled již není platný."; return; }
        var id = Guid.NewGuid();
        try
        {
            if (_tracker == null) throw new IOException();
            _tracker.Register(id);
            Notifications.Center.Track(NotificationKind.Operation, id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SubmittingService = false;
            Message = "Nelze uložit identifikátor operace pro případ výpadku. Příkaz nebyl odeslán.";
            return;
        }
        // Stay in Services. Prepare the local detail without racing the submission with a history query.
        ClearSubmission();
        _submission = id;
        _submissionTarget = plan.Targets.FirstOrDefault(t => t.ServiceId == plan.ServiceId)?.Name ?? "AutoStart";
        SelectTab("services");
        Operations.Lookup = id.ToString();
        Operations.Select(id);
        AddResult(id, "Odesílám", ActionName(plan), true);
        try
        {
            var result = await api.ExecuteServiceActionAsync(new(Guid.NewGuid(), id, plan.PlanId), _stop.Token);
            if (_session != session) return;
            AddResult(id, result.State, ActionName(plan) + "   ·   načítám podrobnosti", true);
        }
        catch (ControlException ex) when (ex.Code is "Forbidden" or "PlanExpired" or "PlanConsumed" or "Busy" or "ReviewRequired"
            or "InvalidRequest" or "MonitoringStale" or "UpgradeRequired" or "OperationConflict"
            or "TargetChanged" or "InvalidPlan" or "Conflict" or "WorldUnavailable")
        {
            if (_session != session) return;
            AddResult(id, "Rejected", ReasonText(ex.Code), false);
            NotifyResult(NotificationKind.Operation, id, "Rejected", (plan.Targets.FirstOrDefault(x => x.ServiceId == plan.ServiceId)?.Name ?? "AutoStart") + "  ·  " + ReasonText(ex.Code));
            Finish(id);
        }
        catch
        {
            if (_session == session) AddResult(id, "Ověřuji výsledek", "Odpověď nedorazila. Příkaz se nebude opakovat.", true);
        }
        finally { SubmittingService = false; }
    });

    private Task PollServices(IDesktopAdminSession session, MonitoringFrame frame)
    {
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

    private void Display(ServiceActionReport report, MonitoringFrame frame)
    {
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
        var pending = result.State == "Accepted";
        bool unverified = false;
        if (pending)
        {
            lines.Add(report.StartedUtc == null ? $"Ve frontě do {report.ExecuteByUtc.ToLocalTime():HH:mm:ss}" : "Probíhá provedení");
            _tracker?.Track(id);
        }
        else if (result.State is "Applied" or "Partial" && plan.Action is "Start" or "Restart" or "Reconnect")
        {
            var target = plan.Targets.Single(t => t.ServiceId == plan.ServiceId);
            var since = report.StartedUtc ?? report.AcceptedUtc;
            if (plan.Agent != null && frame.Services.TryGetValue(plan.ServiceId, out var remote) &&
                remote.LinkState == "NotConfigured" && remote.Binding?.RegisteredId == target.Lifecycle)
                lines.Add("4OpenAgent ověřil běh procesu. Kontrola odezvy služby není nastavená.");
            else if (frame.Cursor.ServerEpoch != plan.ServerEpoch)
            {
                unverified = true;
                lines.Add("Orchestrator byl restartován. Nové spojení nelze ověřit.");
            }
            else if (frame.Source == MonitoringSource.Live && frame.Services.TryGetValue(plan.ServiceId, out var service) &&
                service.LinkGeneration > target.LinkGeneration && frame.Samples.TryGetValue(plan.ServiceId, out var sample) &&
                sample.ReceivedAt >= since && ServiceHealthEvaluator.Evaluate(frame, service).Response == ServiceResponse.Healthy)
                lines.Add($"Nové spojení odpovědělo v {sample.ReceivedAt.ToLocalTime():HH:mm:ss}.");
            else if (frame.ServerNow - since > ServiceHealthEvaluator.ResponseLimit)
            {
                unverified = true;
                lines.Add("Nová odpověď do 60 s nebyla ověřena.");
            }
            else
            {
                pending = true;
                lines.Add("Čekáme na odpověď služby z nového spojení.");
                _tracker?.Observe(report);
            }
        }
        string summary = string.Join("\n", lines);
        lines.AddRange(effects.Select(e => $"{e.Service}   ·   {e.Outcome}"));
        var affected = report.Steps.Where(x => x.Persisted == false).Select(x => x.ServiceId).Distinct().ToArray();
        var row = new HistoryRow(id, result.State, string.Join("\n", lines), pending, true)
            { Summary = summary, Effects = effects.ToArray(), TargetId = plan.ServiceId, Targets = plan.Targets,
                FailedRestartId = affected.Length == 1 ? affected[0] : null };
        AddResult(row);
        Operations.ShowTargets(row);
        if (!pending)
        {
            bool restartFailed = result.ReasonCode == "RestartNotPersisted" || report.Steps.Any(x => x.Persisted == false);
            var subject = targetName ?? "AutoStart";
            var context = result.ReasonCode is "ReviewRequired" or "ManuallyReviewed"
                ? $"{subject}   ·   {ReasonText(result.ReasonCode)}"
                : unverified || result.State == "Unknown"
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
            NotifyResult(NotificationKind.Operation, id, unverified && result.State == "Applied" ? "Unverified" : result.State,
                context, restartFailed);
            Finish(id);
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
