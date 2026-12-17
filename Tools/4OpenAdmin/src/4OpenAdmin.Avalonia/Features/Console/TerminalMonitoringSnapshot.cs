using FourOpen.Admin.Client;

namespace FourOpen.Admin.Desktop;

// Use one frame and one access decision for both the feed and the terminal commands.
// Scope changes invalidate the console even when the connection generation stays the same.
internal sealed record TerminalMonitoringSnapshot(MonitoringFrame Frame, string Scope, HashSet<byte> Groups,
    bool CanRead, bool CanMeasure, bool CanReadHistory)
{
    internal static TerminalMonitoringSnapshot Capture(IDesktopAdminSession session, MonitoringFrame frame)
    {
        var management = session as IServiceManagement;
        var permissions = session.Permissions;
        var read = !session.Completion.IsCompleted && permissions.Contains("services.read");
        var groups = frame.Groups.Keys.Concat(frame.Services.Values.Select(s => s.GroupId)).Append((byte)0)
            .Distinct().Where(g => read && (session is not IRealmReader realms || realms.AllowsRealmGroup(g))).ToHashSet();
        var allowed = management?.AllowedServiceGroups == null ? "*" : string.Join(",", management.AllowedServiceGroups.Order());
        var history = read && management?.SupportsServicePlans == true && permissions.Contains("operations.read.own") &&
            (management.ControlTarget == null || permissions.Contains("agents.read"));
        var measure = read && TerminalMonitor.CanMeasure(session);
        var scope = $"{management?.ControlTarget}/{allowed}/{string.Join(",", groups.Order())}/{history}/{measure}/" +
            string.Join(",", permissions.Order(StringComparer.Ordinal));
        return new(frame, scope, groups, read, measure, history);
    }
}

public sealed partial class Workspace
{
    private TerminalMonitoringSnapshot UpdateRows(IDesktopAdminSession session, MonitoringFrame frame)
    {
        var snapshot = TerminalMonitoringSnapshot.Capture(session, frame);
        var management = session as IServiceManagement;
        Services.Update(frame, snapshot.CanRead && management?.SupportsServicePlans == true ? session.Permissions : [],
            management, snapshot.Groups.Contains);
        return snapshot;
    }

    private void ObserveTerminal(TerminalMonitoringSnapshot snapshot)
    {
        if (snapshot.CanRead)
            Output.Observe(snapshot.Frame, Services.AllServices, snapshot.Scope);
        else if (TerminalAvailable) Output.Reset();
        if (TerminalCode != null && _terminalRevision != Output.SessionRevision) CancelService();
        TerminalAvailable = snapshot.CanRead;
    }

    private TerminalMonitoringSnapshot ReadTerminal(IDesktopAdminSession session)
    {
        var snapshot = UpdateRows(session, session.ReadMonitoring());
        ObserveTerminal(snapshot);
        return snapshot;
    }
}
