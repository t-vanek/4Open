using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;

namespace FourOpen.Admin.Desktop;

public sealed partial class Workspace
{
    public OperationsViewModel Operations { get; } = new();
    public AuditViewModel Audit { get; } = new();
    [ObservableProperty] private bool canAudit, showingServices, showingGame, showingAudit;
    [ObservableProperty] private HistoryRow[] announcements = [];

    public Workspace()
    {
        Notifications = new(NavigateNotification);
        Notifications.Center.Changed += RefreshOperationWarning;
        Operations.Received += (report, frame) => Display(report, frame, _tracker?.IsTracking(report.Result.OperationId) == true);
        Operations.Legacy += (id, status, detail, pending) =>
        {
            AddResult(id, status, detail, pending);
            if (!pending) NotifyResult(NotificationKind.Operation, id, status, "Starší zásah služby");
        };
        History.CollectionChanged += (_, _) =>
        {
            Announcements = History.Where(h => !h.ServiceAction).ToArray();
            Operations.UpdateRecent(History);
        };
        Operations.Navigate += id => InspectTarget(id);
        _history.Changed += () => OnPropertyChanged(nameof(BackLabel));
        Services.EnteringDetail += () =>
        {
            if (!_restoring && Page == 0 && SignedIn) _history.Record(Capture());
        };
    }

    private void BindHistory(IDesktopAdminSession session)
    {
        CanReadGame = session.Permissions.Contains("game.operations.read.own");
        CanAudit = session is IAuditReader && session.Permissions.Contains("audit.read");
        CanRead = CanReadGame || CanReadServices || CanAudit;
        if (!CanReadServices)
        {
            _tracker?.Dispose();
            _tracker = null;
            foreach (var row in History.Where(x => x.ServiceAction).ToArray()) History.Remove(row);
        }
        if (!CanReadGame)
        {
            AnnouncementFocus = null;
            foreach (var row in Announcements) History.Remove(row);
        }
        bool changed = Operations.Bind(CanReadServices ? session : null,
            CanReadServices && session is IServiceHistory { SupportsServiceHistory: true });
        changed |= Audit.Bind(CanAudit ? session : null, CanAudit && session is IAuditReader { SupportsAuditSearch: true });
        if (!(ShowingServices && CanReadServices || ShowingGame && CanReadGame || ShowingAudit && CanAudit))
        {
            SelectTab(CanReadServices ? "services" : CanReadGame ? "game" : "audit");
            changed = true;
        }
        if (Page == 3 && !CanRead) Page = 0;
        if (Page == 3 && changed) LoadTab();
        Operations.UpdateCurrent();
    }

    private void SelectTab(string tab)
    {
        ShowingServices = tab == "services" && CanReadServices;
        ShowingGame = tab == "game" && CanReadGame;
        ShowingAudit = tab == "audit" && CanAudit;
    }

    private void LoadTab()
    {
        if (ShowingServices) Operations.RefreshCommand.Execute(null);
        if (ShowingAudit) Audit.RefreshCommand.Execute(null);
    }

    partial void OnPageChanged(int value)
    {
        Security.Synchronize(_context, value == 5);
        Agents.Synchronize(_session, _context, value == 6);
        Home.Refresh();
        if (value != 3) AnnouncementFocus = null;
        if (value == 3 && !_openingResult && !(Busy && ShowingServices)) LoadTab();
    }

    [RelayCommand]
    private void ShowTab(string tab)
    {
        AnnouncementFocus = null;
        SelectTab(tab);
        if (Page == 3) LoadTab();
        else Page = 3;
    }

    [RelayCommand]
    private void ServiceHistory()
    {
        if (!CanReadServices || Services.Selected is not { } target) return;
        Operations.FilterService(target);
        Operations.ActionIndex = Operations.StateIndex = Operations.Period = 0;
        Operations.EndDate = "";
        ShowTab("services");
    }
}
