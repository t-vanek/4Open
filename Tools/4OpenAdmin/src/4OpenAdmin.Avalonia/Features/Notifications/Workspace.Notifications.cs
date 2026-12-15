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
            case NotificationKind.Service:
                if (!rights.Contains("services.read") || !frame.Services.ContainsKey(item.ServiceId) ||
                    !Services.Inspect(item.ServiceId, frame.Cursor.ServerEpoch)) return false;
                Page = 0;
                return true;
            case NotificationKind.Operation:
                if (!CanReadServices || !rights.Contains("services.read") || !rights.Contains("operations.read.own") ||
                    History.FirstOrDefault(x => x.ServiceAction && x.Id == item.OperationId) is not { } row) return false;
                SelectTab("services");
                Operations.Select(item.OperationId);
                Operations.ShowTargets(row);
                Operations.Lookup = item.OperationId.ToString();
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
