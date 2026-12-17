using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    private int _terminalRevision;
    private string? _terminalCode;
    internal string? TerminalCode
    {
        get => _terminalCode;
        private set
        {
            _terminalCode = value;
            Output.Confirming = value != null;
            if (value == null) Output.Countdown = "";
        }
    }
    public string Prompt => $"admin@{InstanceLabel.ToLowerInvariant().Replace(' ', '-')}:~ $";

    internal async Task ExecuteTerminal(string input)
    {
        if (Page != TerminalPage || !TerminalAvailable || _session is not { } session ||
            session.Completion.IsCompleted || Busy) return;
        var snapshot = ReadTerminal(session);
        if (!snapshot.CanRead) return;
        var command = input.Trim();
        if (command.Length == 0) return;
        var preview = TerminalCode != null;
        var retry = preview && _review != null && Output.Selected != null
            ? $" Run {_review.Action.ToLowerInvariant()} {ServiceAddress(Output.Selected)} to preview again." : "";
        Output.BeginInput();
        void Reject(string reason, bool edit = false)
        {
            Output.Answer(reason, "ERROR");
            if (edit && input.Length <= 160 && !input.Any(char.IsControl)) Output.Input = input;
        }
        var cmd = TerminalCommand.Parse(input, out var error);
        if (cmd == null)
        {
            if (TerminalCode != null) CancelService();
            var confirm = command.Split(' ')[0].Equals("confirm", StringComparison.OrdinalIgnoreCase);
            Reject(confirm ? "Invalid confirmation code. Use confirm <code>." : error, !confirm);
            if (preview && Output.SessionRevision == _terminalRevision) Output.Answer("Preview cancelled. No action sent." + retry, "CANCEL");
            return;
        }
        var verb = cmd.Verb;
        var arg = cmd.Argument;
        if (TerminalCode != null && verb != "help")
        {
            if (verb == "confirm" && arg == TerminalCode && _terminalRevision == Output.SessionRevision &&
                Reviewing && _review is { Action: "Start" or "Stop" or "Restart" } && !ImpactChanged)
            {
                Output.Echo(Prompt, "confirm " + TerminalCode, remember: false);
                await SubmitService(TerminalCode);
                if (TerminalCode != null)
                {
                    CancelService();
                    Reject("Preview no longer valid. No action sent." + retry);
                }
                return;
            }
            CancelService();
            if (verb is not ("cancel" or "confirm")) Output.Answer("Previous preview cancelled.", "CANCEL");
        }
        if (verb is not ("cancel" or "confirm") && !CommandAvailable(verb, session, snapshot))
        {
            Reject(TerminalCommand.InfrastructureCommand(verb) ? "Infrastructure unavailable. Check group 0, agent permissions and server support." :
                "Command unavailable. Check permissions, service state and connection.");
            return;
        }
        switch (verb)
        {
            case "confirm":
                Reject(preview ? "Invalid confirmation code. Preview cancelled. No action sent." + retry :
                    "No valid preview. No action sent.");
                return;
            case "operations" or "verify" or "restarts":
                await TerminalHistory(session, cmd, command, snapshot);
                return;
            case "cancel":
                Output.Echo(Prompt, command);
                Output.Answer(preview ? "Preview cancelled. No action sent." : "No active preview.", preview ? "CANCEL" : "HINT");
                return;
            case "clear":
                Output.Echo(Prompt, command);
                Output.ClearScreen();
                return;
            case "history":
                Output.Echo(Prompt, command, remember: false);
                Output.ShowHistory();
                return;
            case "help":
                Output.Echo(Prompt, command);
                TerminalHelp(arg, session, snapshot);
                return;
            case "check":
                Output.Echo(Prompt, command);
                await CheckPatch(session);
                return;
            case "players":
                Output.Echo(Prompt, command);
                TerminalPlayers(snapshot.Frame.Source == MonitoringSource.Live);
                return;
            case "services":
                Output.Echo(Prompt, command);
                TerminalServices();
                return;
        }

        ConsoleService? item = null;
        if (arg != "" && !cmd.Component && !cmd.MonitorList)
        {
            var matches = Output.Services.Where(cmd.Matches).ToArray();
            if (matches is not [var match] || match.Target != match.Row.Target)
            {
                Reject(matches.Length > 1 ? "Multiple matches. Add --group <name> or type services." :
                    "Unknown service. Type services or use Tab.", edit: true);
                return;
            }
            item = match;
        }
        if (arg == "agent" && !CanReadAgent(session))
        {
            Reject("Agent monitoring permission required.");
            return;
        }
        if (cmd.ChangesService && !Available(item!, verb, session, snapshot.Frame))
        {
            Reject("Action unavailable. Check permissions and service state.");
            return;
        }
        if (verb == "log") Output.ShowLog(item, cmd.Level is "warn", cmd);
        Output.Echo(Prompt, command);
        if (verb == "monitor" || verb == "overview" || TerminalCommand.InfrastructureCommand(verb))
            await Output.OpenMonitor(session, cmd, item, snapshot, () => ReadTerminal(session));
        else if (verb is "latency" or "connections" or "dependencies" or "registrations" or "issues")
            Output.ServiceReport(cmd, item, snapshot);
        else if (verb == "log") Output.LogResult();
        else if (cmd.ChangesService) await PreviewTerminalAction(item!, cmd.Action);
        else if (verb is "status" or "health") TerminalStatus(session, cmd, item, snapshot.Frame);
    }

    private async Task PreviewTerminalAction(ConsoleService item, string action)
    {
        if (!CanNavigate || !Live || !item.Target.Matches(_session!.ReadMonitoring()))
        {
            Output.Answer("Live service data required.", "ERROR");
            return;
        }
        if (CanReadServices && History.Any(h => h.ServiceAction && h.Pending))
        {
            Output.Answer("An operation is pending. Run verify first.", "ERROR");
            return;
        }
        Output.Selected = item;
        var revision = Output.SessionRevision;
        await PrepareService(action, terminal: true);
        if (Page != TerminalPage || Output.SessionRevision != revision || Output.Selected != item) return;
        if (TerminalCode == null || _review == null)
        {
            var reason = !CanReadServices ? "Insufficient permission." :
                action == "Start" && item.Row.Health.Process == ServiceStatus.Running ? "Service is already running." :
                action != "Start" && item.Row.Health.Process == ServiceStatus.Stopped ? "Service is stopped." :
                "Check permissions, service state and connection.";
            Output.Answer($"Preview unavailable. {reason}", "ERROR");
            return;
        }
        var plan = _review;
        var target = _displayTargets.First(t => t.ServiceId == item.Target.Id);
        Output.Answer($"{action.ToUpperInvariant()} · {InstanceLabel} · {TerminalCommand.GroupName(item)}", "PREVIEW");
        Output.Answer("IMPACT", "NOTE");
        foreach (var t in _displayTargets)
        {
            bool selected = t.ServiceId == plan.ServiceId;
            var effect = selected ? action : plan.Agent != null ? "May lose World connection" :
                plan.WholeGroup && t.Managed ? "Disable restart" : "No direct action";
            var activity = t.Activity switch
            {
                ServiceActivity.Connections => $"{t.Connections?.ToString() ?? "—"} connections",
                ServiceActivity.Players => $"{t.Users?.ToString() ?? "—"} players",
                _ => ""
            };
            var measured = activity == "" ? "" : t.MeasuredAtUtc?.ToLocalTime().ToString("HH:mm:ss") ?? "unmeasured";
            var name = Output.Services.FirstOrDefault(x => x.Target.Id == t.ServiceId) is { } service
                ? TerminalCommand.Address(service) : t.Name;
            Output.Answer($"  {(t == _displayTargets.Last() ? "└─" : "├─")} {name,-12} {effect,-25} {activity,-16} {measured}".TrimEnd());
        }
        if (plan.Automation != null)
            Output.Answer("Recovery     " + (action == "Stop" && plan.Automation.Recovery ? "Will be disabled" :
                plan.Automation.Recovery ? "Enabled" : "Disabled"), "NOTE");
        if (target.Managed) Output.Answer(action == "Start" ? "Automatic restart will be enabled." :
            "Automatic restart will be disabled for affected managed services.", "NOTE");
        if (Destructive)
        {
            var warning = item.Row.IsLogin ? "New logins will be unavailable. Active logins may be interrupted." :
                item.Row.IsPatch ? "Launcher version checks and updates will be unavailable." :
                item.Row.IsLog ? "Log messages sent during the outage may be lost." :
                target.Users is > 0 ? $"{target.Users} players online. Players may disconnect." :
                target.Users == null ? "Player count unknown. Players may disconnect." : "Service will be unavailable.";
            Output.Answer(warning, "WARN");
        }
        Output.Answer($"confirm {TerminalCode}    cancel    ·    Expires at {plan.ExpiresUtc.ToLocalTime():HH:mm:ss}", "NOTE");
    }

    private async Task TerminalHistory(IDesktopAdminSession session, TerminalCommand cmd, string command,
        TerminalMonitoringSnapshot snapshot)
    {
        var api = session as IServiceManagement;
        var canRead = snapshot.CanReadHistory;
        var canProbe = CanReadProbes(session);
        var services = History.Where(h => canRead && h.ServiceAction &&
            (h.Targets == null || h.Targets.All(t => api!.AllowsServiceGroup(t.GroupId) && CanSee(session, t.GroupId))) &&
            (h.TargetId == 0 || Output.Services.Any(s => s.Target.Id == h.TargetId)));
        var rows = services.Concat(canProbe ? Output.Probes() : []).OrderByDescending(h => Output.OrderOf(h.Id)).ToArray();
        static string Short(Guid id) => id.ToString("N")[..8];
        string Subject(HistoryRow row)
        {
            var name = Output.Services.FirstOrDefault(s => s.Target.Id == row.TargetId);
            return $"{row.TerminalAction?.ToLowerInvariant() ?? "operation"} {(name == null ? "" : ServiceAddress(name))}".TrimEnd();
        }
        static bool Problem(HistoryRow row) => !row.ServiceAction && row.Status == "Stopped" ||
            row.Progress?.RequiresAttention == true ||
            row.Status is "Failed" or "Rejected" or "Partial" or "NotSent" or "Unavailable" or "Unverified" or "Unknown";
        static string Outcome(HistoryRow row) => row.Progress?.Verification is { } check ?
            TerminalHealth.Readiness(check.Readiness) : row.Pending ? "PENDING" : TerminalHealth.Execution(row.Status);
        var arg = cmd.Argument;
        var ids = rows.ToLookup(h => Short(h.Id));
        string Label(Guid id) => ids[Short(id)].Count() == 1 ? Short(id) : id.ToString();
        if (cmd.Verb is "operations" or "restarts" && arg == "")
        {
            Output.Echo(Prompt, command);
            if (cmd.Verb == "restarts")
            {
                rows = rows.Where(h => h.TerminalAction == "Restart" &&
                    (cmd.Since == null || h.SubmittedAt >= snapshot.Frame.ServerNow - cmd.Since))
                    .OrderByDescending(h => h.SubmittedAt).ToArray();
            }
            if (cmd.State == "pending") rows = rows.Where(h => h.Pending).ToArray();
            if (cmd.State == "failed") rows = rows.Where(Problem).ToArray();
            if (rows.Length == 0) Output.Answer("No matching operations in this session.", "HINT");
            foreach (var h in rows.Take(cmd.Last ?? 20))
            {
                var time = cmd.Verb == "restarts" ? $"{h.SubmittedAt?.ToLocalTime():HH:mm:ss}  " : "";
                Output.Answer($"{time}#{Label(h.Id)}  {Subject(h),-28} {Outcome(h)}", Problem(h) ? "DEGRADED" : "TEXT");
            }
            return;
        }
        var key = arg.StartsWith('#') ? arg[1..] : arg;
        var matches = arg == "" ? rows.Take(1).ToArray() :
            rows.Where(h => Short(h.Id) == key || h.Id.ToString() == key).ToArray();
        if (matches is not [var row])
        {
            Output.Answer("Operation not found or ambiguous ID. Type operations.", "ERROR");
            if (arg != "") Output.Input = command;
            return;
        }
        Output.Echo(Prompt, command);
        if (cmd.Verb == "operations")
        {
            Output.Answer($"#{Label(row.Id)} · {Subject(row)} · {Outcome(row)}", Problem(row) ? "WARN" : "NOTE");
            if (row.Progress is { } details)
            {
                Output.Answer($"Accepted      {details.AcceptedUtc.ToLocalTime():HH:mm:ss}");
                ShowVerification(details, true);
            }
            foreach (var step in row.TerminalSteps)
            {
                var service = row.Targets?.FirstOrDefault(t => t.ServiceId == step.ServiceId)?.Name ?? "Instance";
                var outcome = !step.Success ? "FAILED" : step.Persisted == false ? "NOT SAVED" : "COMPLETED";
                Output.Answer($"{service} · {step.Effect} · {outcome}", outcome == "COMPLETED" ? "TEXT" : "WARN");
            }
            if (row.TerminalDetail != null) Output.Answer(row.TerminalDetail, "NOTE");
            return;
        }
        var revision = Output.SessionRevision;
        if (!row.ServiceAction && session is IAgentDiagnostics diagnostics)
        {
            var context = _context;
            bool SameScope() => session == _session && Page == TerminalPage && revision == Output.SessionRevision &&
                context.IsCurrent(session) && Agents.Supported && CanReadAgent(session) &&
                session.Permissions.Contains("services.read") && (api == null || api.AllowsServiceGroup(0));
            try
            {
                var page = await diagnostics.GetAgentDiagnosticsAsync(new(Guid.NewGuid(), row.Id), _stop.Token);
                if (!SameScope()) return;
                var match = page.Match ?? page.History.FirstOrDefault(x => x.OperationId == row.Id);
                if (match?.OperationId != row.Id || page.Instance != null && page.Instance.InstanceId != page.Node.NodeId ||
                    !Output.Services.Any(s => s.Row.IsPatch && s.Target.Id == row.TargetId && s.Target.Node == page.Node.NodeId))
                {
                    Output.Answer("Patch result unavailable for this instance.", "ERROR");
                    return;
                }
                var probe = TerminalProbe.From(match);
                Output.Answer($"#{Label(row.Id)} · check patch · {probe.Message}",
                    probe.Kind switch
                    {
                        "PROBE_OK" => "OK", "PROBE_WAIT" => "PENDING", "PROBE_STOPPED" => "WARN", _ => "ERROR"
                    });
            }
            catch (Exception)
            {
                if (SameScope()) Output.Answer("Could not read the Patch result. Check not repeated.", "ERROR");
            }
            return;
        }
        if (api == null || !canRead) return;
        bool Current() => session == _session && Page == TerminalPage && CanReadServices && revision == Output.SessionRevision &&
            !session.Completion.IsCompleted && session.Permissions.Contains("operations.read.own") &&
            session.Permissions.Contains("services.read") && (api.ControlTarget == null || CanReadAgent(session));
        try
        {
            var report = await api.GetServiceActionReportAsync(row.Id, _stop.Token);
            if (!Current()) return;
            if (report.Result.OperationId != row.Id || row.TargetId != 0 && report.Plan.ServiceId != row.TargetId ||
                !CanReceive(session, report.Plan))
            {
                Output.Answer("Result not available for this session.", "ERROR");
                return;
            }
            var frame = session.ReadMonitoring();
            var tracking = _tracker?.IsTracking(row.Id) == true;
            var progress = ServiceReadinessEvaluator.Evaluate(report, frame, tracking, _tracker?.Scope(row.Id));
            if (tracking && History.Contains(row)) Display(report, frame);
            Output.Answer($"#{Label(row.Id)} · {Subject(row)}", "NOTE");
            ShowVerification(progress, false);
        }
        catch (Exception)
        {
            if (Current()) Output.Answer("Could not read the result. Command not repeated.", "ERROR");
        }
    }
    private void ShowVerification(ServiceOperationProgress progress, bool detailed)
    {
        Output.Answer($"Execution     {TerminalHealth.Execution(progress.CommandState)}");
        var check = progress.Verification;
        var state = TerminalHealth.Readiness(check?.Readiness);
        Output.Answer($"Verification  {state}", progress.RequiresAttention ? "DEGRADED" :
            progress.Pending ? "PENDING" : state is "READY" or "STOPPED" ? "READY" : "TEXT");
        var end = check?.EvaluatedAt ?? progress.CompletedUtc;
        if (end != null) Output.Answer($"Duration      {Math.Max(0, (end.Value - progress.AcceptedUtc).TotalSeconds):0}s");
        if (check == null) return;
        foreach (var step in check.Checks.Where(s => detailed || s.State != VerificationState.Confirmed))
            Output.Answer($"{step.Name} · {TerminalHealth.Check(step)} {step.MeasuredUtc?.ToLocalTime().ToString("HH:mm:ss")}".TrimEnd(),
                step.State == VerificationState.Confirmed ? "OK" : "WARN");
    }
}
