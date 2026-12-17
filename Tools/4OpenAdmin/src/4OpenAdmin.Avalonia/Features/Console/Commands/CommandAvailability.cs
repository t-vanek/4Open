using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    private static bool CanReadProbes(IDesktopAdminSession session) =>
        session is IAgentDiagnostics { SupportsAgentDiagnostics: true } && CanReadAgent(session) &&
        RealmPanel.CanRead(session, 0) && (session as IServiceManagement)?.AllowsServiceGroup(0) != false;

    private CommandAvailability Availability(CommandDefinition d, CommandContext context)
    {
        var (_, session, snapshot) = context;
        if (!snapshot.CanRead) return CommandAvailability.Hidden;
        var live = snapshot.Frame.Source == MonitoringSource.Live;
        bool permitted = d.Access switch
        {
            CommandAccess.Read => true,
            CommandAccess.Measure => snapshot.CanMeasure,
            CommandAccess.Preview => TerminalCode != null && _terminalRevision == Output.SessionRevision,
            CommandAccess.Probe => CanReadProbes(session) && session.Permissions.Contains("agents.probe"),
            CommandAccess.Restarts => snapshot.CanReadHistory,
            CommandAccess.History => snapshot.CanReadHistory || CanReadProbes(session),
            CommandAccess.Control => CanControl(d.Name, session, snapshot),
            _ => false
        };
        if (!permitted) return CommandAvailability.Hidden;
        bool ready = d.Access switch
        {
            CommandAccess.Probe => live && Agents.CanRequest,
            CommandAccess.Control => live && Output.Services.Any(s => Available(s, d.Name, session, snapshot.Frame)),
            _ => true
        };
        return ready ? CommandAvailability.Available : CommandAvailability.Disabled;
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

    private bool Available(ConsoleService item, string verb, IDesktopAdminSession session, MonitoringFrame frame)
    {
        if (verb is not ("start" or "stop" or "restart")) return true;
        if (!CanReadServices || !item.Target.Matches(frame) || History.Any(h => h.ServiceAction && h.Pending)) return false;
        var service = frame.Services[item.Target.Id];
        var driver = ServiceBinding.Resolve(service).Driver;
        if (service.Automation?.Hold == "ReviewRequired" ||
            driver == ServiceDriver.Agent && verb != "stop" && WorldStopped(frame, ParentWorld(item.Row))) return false;
        if (verb == "start") return ActionReason(session, frame, service, "services.start", "Start") == "";
        return ActionReason(session, frame, service, "services.stop", "Stop") == "" &&
            (verb == "stop" || driver is ServiceDriver.Agent or ServiceDriver.Docker &&
                ActionReason(session, frame, service, "services.start", "Restart") == "");
    }

    private IEnumerable<(CommandDefinition Definition, CommandAvailability State)> VisibleCommands(CommandContext context)
    {
        foreach (var definition in CommandRegistry.Default.Entries)
        {
            var state = Availability(definition, context);
            if (state != CommandAvailability.Hidden) yield return (definition, state);
        }
    }
}
