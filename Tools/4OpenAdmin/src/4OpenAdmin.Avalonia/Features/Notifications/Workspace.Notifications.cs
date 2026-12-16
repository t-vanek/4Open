using FourOpen.Admin.Client;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    public NotificationCenterViewModel Notifications { get; }
    private bool _openingResult;
    [ObservableProperty] private Guid? announcementFocus;
    public HistoryRow[] VisibleAnnouncements => AnnouncementFocus is { } id
        ? Announcements.Where(x => x.Id == id).ToArray() : Announcements;
    partial void OnAnnouncementFocusChanged(Guid? value) => OnPropertyChanged(nameof(VisibleAnnouncements));
    partial void OnAnnouncementsChanged(HistoryRow[] value) => OnPropertyChanged(nameof(VisibleAnnouncements));
    [RelayCommand] private void AllAnnouncements() => AnnouncementFocus = null;

    partial void OnReviewingChanged(bool value)
    {
        if (value) Notifications.IsOpen = false;
    }

    private bool ShowServiceResult(Guid id)
    {
        if (Reviewing || _session is not { } session || session.Completion.IsCompleted || !CanReadServices ||
            !session.Permissions.Contains("services.read") || !session.Permissions.Contains("operations.read.own") ||
            History.FirstOrDefault(x => x.ServiceAction && x.Id == id) is not { } row) return false;
        SelectTab("services");
        Operations.Select(id);
        Operations.ShowTargets(row);
        Operations.Lookup = id.ToString();
        return true;
    }

    private bool NavigateNotification(NotificationEntry item)
    {
        if (Reviewing || _session is not { } session || session.Completion.IsCompleted) return false;
        var rights = session.Permissions;
        var frame = session.ReadMonitoring();
        switch (item.Kind)
        {
            case NotificationKind.Connection:
                if (!rights.Contains("services.read")) return false;
                Notifications.ShowingConnection = true;
                return true;
            case NotificationKind.Channel:
                if (!rights.Contains("services.read") || SessionContext.From(frame) != _context ||
                    !RealmPanel.CanRead(session, item.Group) ||
                    !Realms.Conflicts.Any(x => x.Group == item.Group && x.Info.Channel.Id == item.Channel)) return false;
                Navigate(new(DomainArea.Realm, 1, item.Group, Channel: item.Channel));
                return Page == 7 && Route.Channel == item.Channel && Route.Group == item.Group;
            case NotificationKind.Service:
                return InspectTarget(item.ServiceId, item.Dependencies ? "policy" : "overview");
            case NotificationKind.Operation:
                if (!ShowServiceResult(item.OperationId)) return false;
                break;
            case NotificationKind.Announcement:
                if (!CanReadGame || !rights.Contains("game.operations.read.own") ||
                    !Announcements.Any(x => x.Id == item.OperationId)) return false;
                SelectTab("game");
                OperationId = item.OperationId.ToString();
                AnnouncementFocus = item.OperationId;
                break;
            default: return false;
        }
        // Keep the existing, possibly filtered page. A new search would dismiss this local detail.
        _openingResult = true;
        try { Page = 3; }
        finally { _openingResult = false; }
        return true;
    }

    private void NotifyResult(NotificationKind kind, Guid id, string state, string context, bool restartFailed = false)
    {
        if (_session is not { } session || session.Completion.IsCompleted) return;
        if (kind == NotificationKind.Operation
            ? !CanReadServices || !session.Permissions.Contains("operations.read.own") || !session.Permissions.Contains("services.read")
            : !CanReadGame || !session.Permissions.Contains("game.operations.read.own")) return;
        Notifications.Center.Result(kind, id, state, context, session.ReadMonitoring().ServerNow, restartFailed);
    }
}
