using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Control.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    internal string JournalRoot { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "4OpenAdmin", "Pending");
    private ServiceJournal? _journal;
    private readonly Dictionary<Guid, Watch> _watch = [];
    private bool _reading;
    private sealed class Watch
    {
        public int Failures;
        public DateTimeOffset Next;
        public ServiceActionReport? Observe;
    }

    private void ResetManagement()
    {
        CancelService();
        CanReadGame = CanReadServices = CanRead = false;
        _journal = null;
        _watch.Clear();
    }

    private void AddResult(Guid id, string status, string detail, bool pending)
    {
        var index = History.ToList().FindIndex(h => h.ServiceAction && h.Id == id);
        var row = new HistoryRow(id, status, detail, pending, true);
        if (index < 0) History.Insert(0, row);
        else if (History[index] != row) History[index] = row;
    }

    private void Finish(Guid id)
    {
        _watch.Remove(id);
        try { _journal?.Remove(id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "Místní záznam zůstal uložený. Po přihlášení znovu ověříme výsledek.";
        }
    }

    [RelayCommand]
    private Task ConfirmService() => Run(async session =>
    {
        if (_review is not { } plan || session is not IServiceManagement api) return;
        bool valid = Valid(_session!.ReadMonitoring(), plan);
        CancelService();
        if (!valid) { Message = "Náhled již není platný."; return; }
        var id = Guid.NewGuid();
        try
        {
            if (_journal == null) throw new IOException();
            _journal.Add(id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "Nelze uložit identifikátor operace pro případ výpadku. Příkaz nebyl odeslán.";
            return;
        }
        OperationId = id.ToString();
        Page = 3;
        _watch[id] = new();
        AddResult(id, "Odesílám", ActionName(plan), true);
        try
        {
            var result = await api.ExecuteServiceActionAsync(new(Guid.NewGuid(), id, plan.PlanId), _stop.Token);
            if (_session != session) return;
            AddResult(id, result.State, ActionName(plan) + "   ·   načítám podrobnosti", true);
        }
        catch (ControlException ex) when (ex.Code is "Forbidden" or "PlanExpired" or "PlanConsumed" or "Busy"
            or "InvalidRequest" or "MonitoringStale" or "UpgradeRequired" or "OperationConflict")
        {
            if (_session != session) return;
            AddResult(id, "Rejected", ReasonText(ex.Code), false);
            Finish(id);
        }
        catch
        {
            if (_session == session) AddResult(id, "Ověřuji výsledek", "Odpověď nedorazila. Příkaz se nebude opakovat.", true);
        }
    });

    [RelayCommand]
    private Task InspectService() => Run(async session =>
    {
        if (!CanReadServices || session is not IServiceManagement api || !Guid.TryParse(OperationId, out var id))
        {
            Message = "Zadejte platný identifikátor operace.";
            return;
        }
        var report = await api.GetServiceActionReportAsync(id, _stop.Token);
        if (_session == session) Display(report, _session.ReadMonitoring());
    });

    private async Task PollServices(IDesktopAdminSession session, MonitoringFrame frame)
    {
        if (!CanReadServices || session is not IServiceManagement api || _reading || Busy) return;
        if (_journal == null)
        {
            try
            {
                _journal = new(JournalRoot, api);
                foreach (var id in _journal.Read())
                {
                    _watch.TryAdd(id, new());
                    AddResult(id, "Ověřuji výsledek", "Obnova po přihlášení", true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Message = "Místní evidence operací není dostupná.";
            }
        }
        _reading = true;
        try
        {
            foreach (var (id, watch) in _watch.ToArray())
            {
                if (_session != session || Busy || !Live) break;
                if (watch.Observe is { } report) { Display(report, frame); continue; }
                if (frame.ServerNow < watch.Next) continue;
                try
                {
                    var result = await api.GetOperationAsync(id, _stop.Token);
                    if (_session != session || !_watch.ContainsKey(id)) return;
                    var details = await api.GetServiceActionReportAsync(result.OperationId, _stop.Token);
                    if (_session != session || !_watch.ContainsKey(id)) return;
                    watch.Failures = 0;
                    watch.Next = frame.ServerNow.AddSeconds(2);
                    Display(details, session.ReadMonitoring());
                }
                catch
                {
                    if (_session != session || !_watch.ContainsKey(id)) return;
                    if (!Live || session.ReadMonitoring().Source != MonitoringSource.Live) break;
                    watch.Next = frame.ServerNow.AddSeconds(1 << Math.Min(watch.Failures, 4));
                    if (++watch.Failures < 5) continue;
                    AddResult(id, "Unknown", "Výsledek neověřen. Ověřte později podle ID. Příkaz se neopakuje.", false);
                    _watch.Remove(id); // keep the journal entry for the next sign-in
                }
            }
        }
        finally { _reading = false; }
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
        foreach (var step in report.Steps.Where(s => s.ServiceId != 0))
        {
            var name = plan.Targets.First(t => t.ServiceId == step.ServiceId).Name;
            string effect = step.Effect switch
            {
                "Start" => "proces spuštěn", "Stop" => "proces zastaven", "Disconnect" => "původní spojení uzavřeno",
                "EnableRestart" => "restart povolen", _ => "restart zakázán"
            };
            lines.Add($"{name}   ·   " + (!step.Success ? "neprovedeno" : effect + (step.Persisted switch
            {
                true => "   ·   uloženo", false => "   ·   pouze v paměti, zápis selhal", _ => ""
            })));
        }
        var pending = result.State == "Accepted";
        if (pending)
        {
            lines.Add(report.StartedUtc == null ? $"Ve frontě do {report.ExecuteByUtc.ToLocalTime():HH:mm:ss}" : "Probíhá provedení");
            _watch.TryAdd(id, new());
        }
        else if (result.State is "Applied" or "Partial" && plan.Action is "Start" or "Reconnect")
        {
            var target = plan.Targets.Single(t => t.ServiceId == plan.ServiceId);
            var since = report.StartedUtc ?? report.AcceptedUtc;
            if (frame.Cursor.ServerEpoch != plan.ServerEpoch) lines.Add("TControl byl restartován. Nové spojení nelze ověřit.");
            else if (frame.Source == MonitoringSource.Live && frame.Services.TryGetValue(plan.ServiceId, out var service) &&
                service.LinkGeneration > target.LinkGeneration && frame.Samples.TryGetValue(plan.ServiceId, out var sample) &&
                sample.ReceivedAt >= since && ServiceHealthEvaluator.Evaluate(frame, service).Response == ServiceResponse.Healthy)
                lines.Add($"Nové spojení odpovědělo v {sample.ReceivedAt.ToLocalTime():HH:mm:ss}.");
            else if (frame.ServerNow - since > ServiceHealthEvaluator.ResponseLimit) lines.Add("Nová odpověď do 60 s nebyla ověřena.");
            else
            {
                pending = true;
                lines.Add("Čekáme na odpověď služby z nového spojení.");
                _watch[id] = new() { Observe = report };
            }
        }
        AddResult(id, result.State, string.Join("\n", lines), pending);
        if (!pending) Finish(id);
    }

    private static string ReasonText(string reason) => reason switch
    {
        "TargetChanged" => "Cíl nebo stav služby se změnil. Vytvořte nový náhled.",
        "VersionConflict" => "Nastavení změnil jiný operátor. Vytvořte nový náhled.",
        "PlanExpired" => "Platnost pokynu skončila.", "PlanConsumed" => "Náhled byl již použit.",
        "Busy" => "Probíhá jiná operace. Zkuste to později.",
        "Forbidden" => "Chybí oprávnění k této akci nebo skupině.",
        "RestartNotPersisted" => "Zkontrolujte uložení restartů. U dotčené služby zvolte Opravit uložení restartu.",
        "WorldRestartDisabled" => "Nejdříve obnovte automatický restart Worldu v této skupině.",
        "UnverifiedProcess" => "TControl nemohl ověřit identitu procesu.",
        "NoConnection" => "Služba nemá aktivní spojení.",
        "MonitoringStale" => "Čekáme na aktuální snímek TControlu.",
        "CheckService" or "Unconfirmed" => "Výsledek není jistý. Zkontrolujte službu. Příkaz se neopakuje.",
        "ServiceUnavailableOrUnchanged" => "Příkaz se nepodařilo provést.",
        _ => reason
    };
}
