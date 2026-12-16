using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.Desktop;

internal enum DomainArea { Realm, Instance, Infrastructure }
internal sealed record DomainRoute(DomainArea Area, int Tab = 0, byte Group = 0, byte? Channel = null,
    RealmMap? Map = null, int MapPage = 0, bool Week = false);

public sealed partial class Workspace
{
    internal DomainPanel Home { get; } = new();
    internal DomainRoute Route { get; private set; } = new(DomainArea.Realm);
    [ObservableProperty] private bool canBrowse;
    [ObservableProperty] private bool serviceUnavailable;
    private readonly NavigationHistory _history = new();
    private bool _restoring;
    public string BackLabel => _history.Previous is { Length: > 0 } label ? $"‹  Zpět · {label}" : "‹  Zpět";
    internal bool CanGoBack => _history.CanGoBack;
    internal bool CanGoForward => _history.CanGoForward;
    internal Func<Avalonia.Vector>? CaptureScroll;
    internal Action<Avalonia.Vector>? RestoreScroll;
    // A management allowlist only constrains actions. Realm readers also supply the current view scope.
    private static bool CanSee(IDesktopAdminSession session, byte group) =>
        session is not IRealmReader reader || reader.AllowsRealmGroup(group);

    internal bool CanMonitor => _session?.Permissions.Contains("services.read") == true;

    private NavigationRoute Capture() => new(Page, Route, Page == 0 ? Services.Selected?.Target : null,
        Page == 0 ? Services.SaveList() : null, Services.DetailTab, Services.PeriodIndex, CaptureScroll?.Invoke() ?? default)
        { Label = Trail().LastOrDefault()?.Label };

    partial void OnPageChanging(int oldValue, int newValue)
    {
        if (oldValue == 2) Invalidate();
        if (oldValue == 0 && newValue != 0 && PanelOpen) CloseServicePanel();
        if (_restoring || !SignedIn) return;
        _history.Record(Capture());
        ServiceUnavailable = false;
        if (newValue == 7) Route = new(DomainArea.Instance);
    }

    private bool CanNavigate => !PanelOpen && _session is { } session && !session.Completion.IsCompleted &&
        session.Generation == _context.Generation && _context == SessionContext.From(session.ReadMonitoring());

    internal bool Allowed(int page) => page switch
    {
        0 => CanMonitor, 1 => CanSearch, 2 => CanAnnounce, 3 => CanRead, 4 => true,
        5 => Security.Supported, 6 => Agents.Supported, 7 => CanBrowse && CanMonitor, _ => false
    };

    private bool HasRealm(byte group, MonitoringFrame frame) =>
        Realms.Groups.Contains(group) && _session != null && RealmPanel.CanRead(_session, group) &&
        frame.Services.Values.Any(s => s.GroupId == group && s.TypeId == Proto.SVRGRP_WORLDSVR);

    private bool Valid(NavigationRoute route, MonitoringFrame frame)
    {
        if (!Allowed(route.Page) || _session is not { } session) return false;
        if (route.Target is { } target)
            return target.Matches(frame) && CanSee(session, target.Group);
        return route.Page != 7 || route.Domain.Area != DomainArea.Realm ||
            HasRealm(route.Domain.Group, frame);
    }

    private void Apply(NavigationRoute next, bool history = false)
    {
        var current = Capture();
        if (!history && !ServiceUnavailable && current.Page == next.Page && current.Target == next.Target &&
            (next.Page != 7 || current.Domain == next.Domain))
        {
            if (next.Target != null) Services.TabCommand.Execute(next.Tab);
            return;
        }
        if (!history && !ServiceUnavailable) _history.Record(current);
        _restoring = true;
        try
        {
            ServiceUnavailable = false;
            if (next.Page != 0 && Page == 0) Services.LeaveDetail();
            if (next.Page == 7)
            {
                Route = next.Domain;
                if (Route.Area == DomainArea.Realm) ChooseRealm(Route.Group);
            }
            if (next.Page == 0)
            {
                if (next.Target == null || history) Services.LeaveDetail();
                if (next.List != null) Services.RestoreList(next.List);
                if (next.Target is { } target)
                {
                    var frame = _session!.ReadMonitoring();
                    if (SessionContext.From(frame) == _context && Valid(next, frame) &&
                        Services.AllServices.Any(r => r.Target == target) && Services.Inspect(target.Id, frame.Cursor.ServerEpoch))
                    {
                        Services.TabCommand.Execute(next.Tab);
                        Services.PeriodIndex = next.Period;
                    }
                    else
                    {
                        Services.LeaveDetail();
                        ServiceUnavailable = true;
                    }
                }
            }
            Page = next.Page;
            Home.Refresh();
            if (history || next.Page == 0) RestoreScroll?.Invoke(next.Offset);
        }
        finally { _restoring = false; }
    }

    internal void StartHome()
    {
        if (CanBrowse) OpenHome();
        else if (!CanMonitor) OpenModule(4);
        _history.Clear();
        Home.Refresh();
    }

    [RelayCommand] private void OpenHome() => Navigate(new(DomainArea.Instance));
    [RelayCommand] private void AllServices() => OpenModule(0);

    internal void OpenModule(int page)
    {
        if (!CanNavigate || !Allowed(page)) return;
        if (page == 7) OpenHome();
        else Apply(new(page, Route, null, null, "overview", 0, default));
    }

    internal void Navigate(DomainRoute route)
    {
        if (!CanNavigate || !Allowed(7)) return;
        if (route.Area == DomainArea.Realm && !HasRealm(route.Group, _session!.ReadMonitoring())) return;
        Apply(new(7, route, null, null, "overview", 0, default));
    }

    internal bool InspectTarget(uint id, string tab = "overview", ServiceTarget? expected = null)
    {
        if (!CanNavigate || !CanMonitor) return false;
        var frame = _session!.ReadMonitoring();
        if (SessionContext.From(frame) != _context || !frame.Services.TryGetValue(id, out var item) ||
            !CanSee(_session, item.GroupId)) return false;
        var target = ServiceTarget.From(item);
        if (expected != null && target != expected || !Services.AllServices.Any(r => r.Target == target)) return false;
        Apply(new(0, Route, target, null, tab, 0, default));
        return Services.Selected?.Target == target && !ServiceUnavailable;
    }

    [ObservableProperty] private bool hasMapChannels;
    [ObservableProperty] private string mapChannels = "", channelLink = "";

    private void UpdateMapChannels()
    {
        if (!CanBrowse || Services.Selected is not { IsMap: true } row ||
            !Realms.Groups.Contains(row.GroupId) || Realms.Frame is not { } frame ||
            !row.Target.Matches(frame))
        {
            HasMapChannels = false;
            MapChannels = ChannelLink = "";
            return;
        }
        var hosts = frame.Services.Values.Where(s => s.GroupId == row.GroupId &&
            s.TypeId == Proto.SVRGRP_WORLDSVR).ToArray();
        MapChannels = "Registrace v herním světě není ověřená.";
        if (hosts is [var world] && Realms.Live)
        {
            var service = frame.Services[row.Id];
            var status = MapRegistration.Read(frame, service, world).State;
            if (status == CheckState.Unmet) MapChannels = "Registrace v herním světě chybí.";
            if (status == CheckState.Satisfied)
            {
                var ids = frame.Samples[world.Id].RegisteredMaps?.FirstOrDefault(m => m.InstanceId == row.Target.Number)?.Channels;
                MapChannels = "Registrováno v herním světě" + (ids == null ? "" :
                    ids.Length == 0 ? "  ·  Bez hlášených kanálů" : "  ·  Kanály " + string.Join(", ", ids));
            }
        }
        var problem = Realms.Conflicts.FirstOrDefault(c => c.Group == row.GroupId).Info;
        ChannelLink = problem == null ? "Kanály  ›" : $"Prověřit {problem.Name}  ›";
        HasMapChannels = true;
    }

    [RelayCommand]
    private void ViewChannels()
    {
        if (!HasMapChannels || Services.Selected is not { IsMap: true } row) return;
        var channel = Realms.Conflicts.FirstOrDefault(c => c.Group == row.GroupId).Info;
        Navigate(new(DomainArea.Realm, 1, row.GroupId, Channel: channel?.Channel.Id));
    }

    internal void Traverse(bool forward)
    {
        if (!CanNavigate || Notifications.IsOpen) return;
        var frame = _session!.ReadMonitoring();
        if (SessionContext.From(frame) != _context) return;
        if (_history.Take(forward, ServiceUnavailable ? null : Capture(), x => Valid(x, frame)) is { } next)
        {
            // A sort or filter edited beside the detail still belongs to the open list.
            if (!forward && Page == 0 && !Services.Inspecting && Services.Selected != null && next.Page == 0 && next.Target == null)
                next = next with { List = Services.SaveList() };
            Apply(next, true);
        }
        else Home.Refresh();
    }

    private void CheckNavigation(IDesktopAdminSession session, MonitoringFrame frame, bool changed)
    {
        if (changed) _history.Clear();
        if (Services.Selected is not { } selected || !changed && CanMonitor &&
            selected.Target.Matches(frame) && CanSee(session, selected.GroupId)) return;
        Services.LeaveDetail();
        ServiceUnavailable = Page == 0 && CanMonitor;
    }

    private void UpdateDomains(IDesktopAdminSession session, MonitoringFrame frame)
    {
        var next = session is IInstanceReader || Realms.Available;
        if (!next)
        {
            if (CanBrowse) ResetDomains();
            return;
        }
        CanBrowse = true;
        if (Home.Frame is { } old && (old.Generation != frame.Generation || old.Cursor.ServerEpoch != frame.Cursor.ServerEpoch))
            Route = new(Route.Area, Group: Route.Group);
        if (Route.Area == DomainArea.Realm && !Realms.Groups.Contains(Route.Group))
            Route = Route.Group == 0 && Realms.Available ? new(DomainArea.Realm, Group: Realms.Group) : new(DomainArea.Instance);
        UpdateMapChannels();
        Home.Update(session, frame, this);
    }

    private void ResetDomains()
    {
        CanBrowse = false;
        Home.Reset();
        Route = new(DomainArea.Realm);
        if (!CanMonitor) ServiceUnavailable = false;
        if (Page == 7) Page = CanMonitor ? 0 : 4;
        _history.Clear();
        Home.Refresh();
    }
}
