using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

internal sealed record CommandDecision(CommandAvailability Availability, string? Reason = null,
    string? Recommendation = null, ConsoleService? Target = null)
{
    internal static readonly CommandDecision Ready = new(CommandAvailability.Available);
    internal static readonly CommandDecision Hidden = new(CommandAvailability.Hidden, "Command unavailable.");
    internal static readonly CommandDecision NoInfrastructure = new(CommandAvailability.Hidden,
        "Infrastructure unavailable.", "Check group 0, agent permissions and server support.");
    internal static CommandDecision Blocked(string reason, string? recommendation = null) =>
        new(CommandAvailability.Disabled, reason, recommendation);

    internal bool Visible => Availability != CommandAvailability.Hidden;
    internal bool CanExecute => Availability == CommandAvailability.Available;
    internal string Status => Availability == CommandAvailability.Disabled ? $"Unavailable · {Reason}" : Reason ?? "";
    internal string Message => Status + (Recommendation == null ? "" : "  " + Recommendation);
}

public sealed partial class Workspace
{
    private static bool CanReadProbes(IDesktopAdminSession session) =>
        session is IAgentDiagnostics { SupportsAgentDiagnostics: true } && CanReadAgent(session) &&
        RealmPanel.CanRead(session, 0) && (session as IServiceManagement)?.AllowsServiceGroup(0) != false;

    // A definition alone describes the command in help. With parsed arguments, resolve
    // the same target and option constraints for completion and for execution.
    private CommandDecision EvaluateCommand(CommandDefinition d, CommandContext context, TerminalCommand? cmd = null)
    {
        var (_, session, snapshot) = context;
        var frame = snapshot.Frame;
        if (!snapshot.CanRead) return CommandDecision.Hidden;
        switch (d.Access)
        {
            case CommandAccess.Read:
                break;
            case CommandAccess.Measure:
                if (!snapshot.CanMeasure) return CommandDecision.NoInfrastructure;
                break;
            case CommandAccess.Preview:
                if (TerminalCode == null || _terminalRevision != Output.SessionRevision) return CommandDecision.Hidden;
                if (d.Argument == CommandArgument.Code &&
                    (!Reviewing || ImpactChanged || _review is not { Action: "Start" or "Stop" or "Restart" } plan ||
                     session.Generation != frame.Generation || !Valid(frame, plan)))
                    return CommandDecision.Blocked(_review?.ExpiresUtc <= frame.ServerNow ? "preview expired" : "preview invalid",
                        "Preview the command again.");
                break;
            case CommandAccess.Probe:
                if (!CanReadProbes(session) || !session.Permissions.Contains("agents.probe")) return CommandDecision.Hidden;
                if (frame.Source != MonitoringSource.Live) return CommandDecision.Blocked(frame.Source.ToString());
                var patch = ResolvePatch(frame);
                if (!patch.Decision.CanExecute) return patch.Decision;
                if (!Agents.CanRequest || session.LiveSnapshot == null || session.Generation != frame.Generation ||
                    _context != SessionContext.From(frame))
                    return CommandDecision.Blocked("waiting for agent diagnostics");
                if (Agents.PatchCheckPending)
                    return CommandDecision.Blocked("Patch check pending", "Wait for the result.");
                break;
            case CommandAccess.Restarts:
                if (!snapshot.CanReadHistory) return CommandDecision.Hidden;
                break;
            case CommandAccess.History:
                if (!snapshot.CanReadHistory && !CanReadProbes(session)) return CommandDecision.Hidden;
                break;
            case CommandAccess.Control:
                if (!CanControl(d.Name, session, snapshot)) return CommandDecision.Hidden;
                if (frame.Source != MonitoringSource.Live) return CommandDecision.Blocked(frame.Source.ToString());
                if (History.Any(h => h.ServiceAction && h.Pending))
                    return CommandDecision.Blocked("operation pending", "Run operations --pending or verify.");
                if (cmd == null && !Output.Services.Any(s => CanActOn(s, d.Name, session, frame)))
                    return CommandDecision.Blocked("no eligible target");
                break;
            default:
                return CommandDecision.Hidden;
        }

        if (cmd == null) return CommandDecision.Ready;
        if (d.Argument == CommandArgument.Target && cmd.Argument == "agent" && !CanReadAgent(session))
            return new(CommandAvailability.Hidden, "Agent monitoring permission required.");
        if (cmd.RequiresInfrastructure && !snapshot.CanMeasure) return CommandDecision.NoInfrastructure;
        if (!cmd.TakesTarget) return CommandDecision.Ready;

        var matches = Output.Services.Where(cmd.Matches).Take(2).ToArray();
        if (matches.Length > 1)
            return CommandDecision.Blocked("Multiple matches.", "Add --group <name> or type services.");
        if (matches is not [var item] || item.Target != item.Row.Target)
            return CommandDecision.Blocked("Unknown service.", "Type services or use Tab.");
        if (d.RequiresConfirmation && !CanActOn(item, d.Name, session, frame))
            return CommandDecision.Blocked("action unavailable for this target", "Check permissions and service state.");
        return new(CommandAvailability.Available, Target: item);
    }

    private (Guid? Node, CommandDecision Decision) ResolvePatch(MonitoringFrame frame)
    {
        var patches = Output.Services.Where(s => s.Row.IsPatch && s.Target.Matches(frame)).Take(2).ToArray();
        if (patches is not [var patch])
            return (null, CommandDecision.Blocked(patches.Length == 0 ? "no Patch service" : "multiple Patch services",
                "Run services to check the targets."));
        if (frame.AgentFor(frame.Services[patch.Target.Id]) is not { Link: AgentLink.Live } report)
            return (null, CommandDecision.Blocked("Patch requires a live agent", "Check status agent."));
        return (report.NodeId, CommandDecision.Ready);
    }

    // Distinguish missing access from a supported action waiting for a suitable live target.
    private bool CanControl(string verb, IDesktopAdminSession session, TerminalMonitoringSnapshot snapshot)
    {
        if (!snapshot.CanReadHistory || session is not IServiceManagement manager ||
            verb != "stop" && !session.Permissions.Contains("services.start") ||
            verb != "start" && !session.Permissions.Contains("services.stop")) return false;
        foreach (var item in Output.Services)
        {
            if (!manager.AllowsServiceGroup(item.Target.Group) ||
                !snapshot.Frame.Services.TryGetValue(item.Target.Id, out var service)) continue;
            var binding = ServiceBinding.Resolve(service);
            if (binding.Source == ProcessSource.Agent && (binding.Driver != ServiceDriver.Agent ||
                manager.ControlTarget?.NodeId != binding.NodeId || !session.Permissions.Contains("agents.control") ||
                !CanReadAgent(session))) continue;
            if (verb == "start" && binding.Supports("Start") || verb == "stop" && binding.Supports("Stop") ||
                verb == "restart" && binding.Driver is ServiceDriver.Agent or ServiceDriver.Docker &&
                binding.Supports("Stop") && binding.Supports("Restart")) return true;
        }
        return false;
    }

    private bool CanActOn(ConsoleService item, string verb, IDesktopAdminSession session, MonitoringFrame frame)
    {
        if (!CanReadServices || !item.Target.Matches(frame)) return false;
        var service = frame.Services[item.Target.Id];
        var driver = ServiceBinding.Resolve(service).Driver;
        if (service.Automation?.Hold == "ReviewRequired" ||
            driver == ServiceDriver.Agent && verb != "stop" && WorldStopped(frame, ParentWorld(item.Row))) return false;
        if (verb == "start") return ActionReason(session, frame, service, "services.start", "Start") == "";
        return ActionReason(session, frame, service, "services.stop", "Stop") == "" &&
            (verb == "stop" || driver is ServiceDriver.Agent or ServiceDriver.Docker &&
                ActionReason(session, frame, service, "services.start", "Restart") == "");
    }

    private IEnumerable<(CommandDefinition Definition, CommandDecision Decision)> VisibleCommands(CommandContext context)
    {
        foreach (var definition in CommandRegistry.Default.Entries)
        {
            var decision = EvaluateCommand(definition, context);
            if (decision.Visible) yield return (definition, decision);
        }
    }
}
