using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    private static bool CanReadAgent(IDesktopAdminSession session) => session.Permissions.Contains("agents.read");

    private void TerminalServices()
    {
        if (Output.Services.Length == 0) { Output.Answer("No services available.", "HINT"); return; }
        var rows = Output.Services.Select(s => (Item: s, Name: ServiceAddress(s), Group: TerminalCommand.GroupName(s))).ToArray();
        var width = Math.Clamp(rows.Max(r => r.Name.Length) + 2, 14, 38);
        var group = Math.Clamp(rows.Max(r => r.Group.Length) + 2, 14, 26);
        string Line(string name, string realm, string state, string count) =>
            $"{name.PadRight(width)} {realm.PadRight(group)} {state,-10} {count,7}";
        Output.Answer(Line("SERVICE", "GROUP", "STATUS", "PLAYERS"), "NOTE");
        foreach (var (item, name, realm) in rows)
            Output.Answer(Line(name, realm, item.Status, item.Live && item.Row.ShowPlayers ? item.Row.Players : "—"),
                item.NeedsAttention ? "DEGRADED" : item.Status == "READY" ? "READY" : "TEXT", name);
        Output.Answer($"{rows.Length} services · {Output.ServiceSummary} · {rows.Count(x => x.Item.NeedsAttention)} need attention", "NOTE");
    }

    private void TerminalPlayers()
    {
        Output.Answer($"ONLINE       {Output.PlayersOnline}");
        if (!Live) { Output.Answer("Live player counts unavailable.", "WARN"); return; }
        foreach (var group in Output.Services.Where(s => s.Row.ShowPlayers).GroupBy(s => s.Target.Group))
        {
            foreach (var world in group.Where(s => s.Row.IsWorld))
                Output.Answer($"{TerminalCommand.GroupName(world),-18} {world.Row.Players,7}");
            var maps = group.Where(s => !s.Row.IsWorld).ToArray();
            foreach (var map in maps)
                Output.Answer($"{(map == maps.Last() ? "└─" : "├─")} {TerminalCommand.Address(map),-15} {map.Row.Players,7}");
        }
        if (Output.PlayersOnline == "—") Output.Answer("World count incomplete. Map counts are not added to the total.", "WARN");
    }

    private void TerminalStatus(IDesktopAdminSession session, TerminalCommand cmd, ConsoleService? item)
    {
        var frame = session.ReadMonitoring();
        var live = frame.Source == MonitoringSource.Live;
        bool health = cmd.Verb == "health";
        if (cmd.Argument == "" && !health) Output.Answer($"INSTANCE      {InstanceLabel}");
        if (item != null)
        {
            Output.Answer($"{TerminalCommand.Address(item)} · {TerminalCommand.GroupName(item)} · {item.Status}",
                item.NeedsAttention ? "WARN" : item.Status == "READY" ? "OK" : "TEXT");
            if (health)
            {
                var response = item.Live && item.StoppedAt == null
                    ? item.Row.Health.Response.ToString().ToUpperInvariant() : "UNKNOWN";
                var process = !item.Live ? "UNKNOWN" : item.StoppedAt != null ? "STOPPED" : item.Row.Health.Process.ToString().ToUpperInvariant();
                Output.Answer($"  Process       {process}");
                Output.Answer($"  Connection    {response}");
                if (item.Row.IsMap)
                    Output.Answer($"  Registration  {(!item.Live || item.Registration == null ? "UNKNOWN" : item.Missing ? "MISSING" : "CONFIRMED")}",
                        item.Missing ? "DEGRADED" : "TEXT");
                Output.Answer($"  Last sample   {frame.Samples.GetValueOrDefault(item.Target.Id)?.ReceivedAt.ToLocalTime().ToString("HH:mm:ss") ?? "—"}", "NOTE");
            }
            if (item.Explanation != "" && !(health && item.Missing)) Output.Answer(item.Explanation, "NOTE");
            return;
        }

        string source = live ? "CONNECTED" : frame.Source.ToString().ToUpperInvariant();
        if (cmd.Argument == "orchestrator" || cmd.Argument == "" && (!health || !live))
        {
            Output.Answer($"ORCHESTRATOR  {source}", live ? "TEXT" : "WARN");
            if (health) Output.Answer($"Last cycle    {frame.LastCycle?.ToLocalTime().ToString("HH:mm:ss") ?? "—"}", "NOTE");
        }
        var agents = Output.Services.Select(s => frame.Services.GetValueOrDefault(s.Target.Id)).OfType<Service>()
            .Select(frame.AgentFor).OfType<AgentObservation>().GroupBy(a => a.NodeId).ToArray();
        bool agentIssue = false;
        if (cmd.Argument is "" or "agent" && CanReadAgent(session))
        {
            if (agents.Length == 0)
            {
                agentIssue = cmd.Component || Output.Services.Any(s => s.Target.Node != null);
                if (agentIssue || !health) Output.Answer("AGENT         No reports available", agentIssue ? "WARN" : "NOTE");
            }
            foreach (var group in agents)
            {
                var agent = group.FirstOrDefault(a => a.Link != AgentLink.Live) ?? group.First();
                bool connected = agent.Link == AgentLink.Live;
                agentIssue |= !connected || group.Any(a => !a.SupportsReading || a.Process == AgentProcess.Unknown);
                if (!cmd.Component && health && connected && group.All(a => a.SupportsReading && a.Process != AgentProcess.Unknown)) continue;
                Output.Answer($"AGENT         {agent.NodeName} · {(connected ? "CONNECTED" : agent.Link.ToString().ToUpperInvariant())}",
                    connected ? "TEXT" : "WARN");
                if (!health) continue;
                var age = agent.LastReportUtc is { } time
                    ? FormattableString.Invariant($"{Math.Max(0, (frame.ServerNow - time).TotalSeconds + agent.SampleAgeMs / 1000d):0.0}s") : "—";
                Output.Answer($"Last report   {agent.LastReportUtc?.ToLocalTime().ToString("HH:mm:ss") ?? "—"} · age {age}");
                var measured = group.Count(a => a.Link == AgentLink.Live && a.SupportsReading && a.Process != AgentProcess.Unknown);
                Output.Answer($"Measurements  {measured}/{group.Count()} available", measured == group.Count() ? "TEXT" : "WARN");
            }
        }
        if (cmd.Component) return;
        var problems = Output.Services.Where(s => s.Status != "READY").ToArray();
        string state = !live || Output.Services.Length == 0 ? "UNKNOWN" :
            problems.Any(s => s.Status == "FAILED") ? "FAILED" :
            agentIssue || problems.Any(s => s.NeedsAttention) ? "DEGRADED" :
            problems.Length == 0 ? "READY" : problems.Select(s => s.Status).Distinct().Count() == 1 ? problems[0].Status : "DEGRADED";
        if (!health)
        {
            Output.Answer($"SERVICES      {Output.ServiceSummary}");
            Output.Answer($"PLAYERS       {Output.PlayersOnline}");
            Output.Answer($"HEALTH        {state}", state == "READY" ? "READY" : "DEGRADED");
        }
        else if (state == "READY") Output.Answer($"All {Output.Services.Length} services are healthy.", "OK");
        else if (!live || Output.Services.Length == 0) Output.Answer("No live service measurements.", "WARN");
        if (!live) return;
        foreach (var service in problems.Where(s => s.AffectedMap == null || health))
        {
            var reason = service.Explanation;
            Output.Answer($"{ServiceAddress(service)} · {service.Status}" + (reason == "" ? "" : $" · {reason}"),
                service.Status == "FAILED" ? "ERROR" : service.Status == "PENDING" ? "PENDING" : "WARN");
            if (health)
                foreach (var issue in service.Row.Issues.Select(i => TerminalHealth.Issue(i.Problem.Code)).Where(x => x != reason))
                    Output.Answer("  └─ " + issue, "NOTE");
        }
    }

    private Task CheckPatch(IDesktopAdminSession session)
    {
        var revision = Output.SessionRevision;
        var context = _context;
        Guid? Node()
        {
            var frame = session.ReadMonitoring();
            var patches = Output.Services.Where(s => s.Row.IsPatch && s.Target.Matches(frame)).ToArray();
            return patches is [var patch] && frame.AgentFor(frame.Services[patch.Target.Id]) is { Link: AgentLink.Live } report
                ? report.NodeId : null;
        }
        bool Current() => session == _session && revision == Output.SessionRevision && context.IsCurrent(session) &&
            session.Permissions.Contains("agents.read") && session.Permissions.Contains("services.read") &&
            (session is not IServiceManagement manager || manager.AllowsServiceGroup(0));
        if (!Current() || !Agents.Supported || !Agents.CanRequest || !session.Permissions.Contains("agents.probe") || Node() is not Guid node)
        {
            Output.Answer("Patch check requires permission and a live agent.", "ERROR");
            return Task.CompletedTask;
        }
        return Agents.CheckPatch(session, context, node, () => Current() && Page == TerminalPage && Node() == node,
            probe =>
            {
                if (Current()) Output.RecordProbe(probe);
            });
    }
}
