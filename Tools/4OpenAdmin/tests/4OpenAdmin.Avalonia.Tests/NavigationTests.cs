using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    private static async Task<Workspace> OpenDomain(DomainSession session)
    {
        session.Advance(1);
        var vm = new Workspace { EnvironmentName = "Praha-01" };
        await vm.Attach(session);
        vm.StartHome();
        vm.OpenModule(7);
        await vm.Tick();
        return vm;
    }

    [Fact]
    public void OperationsConsoleShipsWithoutTheRetiredViews()
    {
        var desktop = typeof(MainWindow).Assembly;
        Type[] retired = [typeof(ApplicationShell), typeof(DomainView), typeof(ServicesView), typeof(ServiceRail),
            typeof(AgentView), typeof(ConnectionView), typeof(OperationsView), typeof(SecurityView), typeof(NotificationFlyout)];
        foreach (var view in retired) Assert.Null(desktop.GetType(view.FullName!));
    }

    [AvaloniaTheory]
    [InlineData(1200, 800)]
    [InlineData(860, 650)]
    public async Task OperationsConsoleIsTheOnlyWorkspaceAndNavigationShortcutsAreRetired(int width, int height)
    {
        var session = new DomainSession();
        var vm = new Workspace { Page = Workspace.TerminalPage, EnvironmentName = "Praha-01" };
        await vm.Attach(session);
        await vm.Tick();
        Assert.Equal(0, session.DirectoryReads);
        Assert.Equal(0, session.Inventories);
        Assert.Equal(0, session.Measurements);
        var window = new MainWindow(vm) { Width = width, Height = height };
        window.Show();
        try
        {
            Render(window, $"console-root-{width}");
            vm.Output.Search = "Lapiris";
            Press(window, PhysicalKey.F2);
            Press(window, PhysicalKey.F12);
            foreach (var key in new[] { PhysicalKey.ArrowLeft, PhysicalKey.ArrowRight, PhysicalKey.ArrowUp, PhysicalKey.Home })
            {
                window.KeyPressQwerty(key, RawInputModifiers.Alt);
                window.KeyReleaseQwerty(key, RawInputModifiers.Alt);
            }
            ClickDomain(window, "SearchOutput");
            ClickDomain(window, "MoreOutput");
            var controls = window.GetVisualDescendants().OfType<Control>().ToArray();
            Assert.Single(controls.OfType<ConsoleView>());
            Assert.DoesNotContain(controls, c => c.Name is "Bell" or "NavigationBar" or "ServicesView" or "ItemsView"
                or "AnnouncementView" or "HistoryView" or "LinkView" or "SecurityView" or "AgentsView"
                or "TerminalShortcut" or "ServicePicker" or "ConsoleManage" or "ConsoleHistory" or "ConsoleServiceList" or "ConsoleProgress");
            Assert.True(window.FindControl<Button>("Logout")!.IsEffectivelyEnabled);
            Assert.False(vm.PanelOpen || vm.ProgressOpen || vm.Notifications.IsOpen);
            Assert.Equal(8, vm.Page);
            Assert.Equal("Lapiris", vm.Output.Search);
            Assert.Equal(0, session.Submissions);
        }
        finally { window.Close(); await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task DomainHistorySeparatesParentFromOriginAndPreservesTabAndList()
    {
        var session = new DomainSession();
        var vm = await OpenDomain(session);
        var channel = new DomainRoute(DomainArea.Realm, 1, 1, Channel: 2);
        vm.Navigate(channel);
        Assert.True(vm.InspectTarget(103));
        var canonical = vm.Trail().Select(c => c.Label).ToArray();
        Assert.Equal("Mapová služba 1", canonical.Last());
        Assert.Contains("1, 2, 3", vm.MapChannels);
        Assert.Contains("Kanál 2", vm.BackLabel);
        vm.Services.TabCommand.Execute("performance");
        vm.Services.PeriodIndex = 2;
        vm.Parent();
        Assert.Equal(new DomainRoute(DomainArea.Realm, 3, 1), vm.Route);
        vm.Traverse(false);
        Assert.True(vm.Services.PerformanceTab);
        Assert.Equal(2, vm.Services.PeriodIndex);
        vm.Traverse(false);
        Assert.Equal(channel, vm.Route);
        vm.Traverse(true);
        Assert.True(vm.Services.PerformanceTab);
        vm.OpenModule(0);
        Assert.False(vm.CanGoForward);
        Assert.Null(vm.Services.Selected);
        vm.Services.Query = "Login";
        vm.Services.SortCommand.Execute(ServiceColumn.Name);
        vm.Services.Grouping = vm.Services.Groupings.Last();
        var list = vm.Services.SaveList();
        Assert.True(vm.InspectTarget(103, "policy"));
        Assert.Equal(canonical, vm.Trail().Select(c => c.Label));
        vm.Services.ResetCommand.Execute(null);
        vm.Traverse(false);
        Assert.Equal(list, vm.Services.SaveList());
        Assert.Null(vm.Services.Selected);
        vm.Traverse(true);
        Assert.Equal(103u, vm.Services.Selected!.Id);
        Assert.True(vm.Services.PolicyTab);
        vm.Navigate(new(DomainArea.Infrastructure, 2));
        Assert.True(vm.InspectTarget(103));
        Assert.Equal(canonical, vm.Trail().Select(c => c.Label));
        Assert.Contains("Procesy", vm.BackLabel);
        vm.Traverse(false);
        Assert.Equal(new DomainRoute(DomainArea.Infrastructure, 2), vm.Route);
        await vm.LogoutCommand.ExecuteAsync(null);
        Assert.False(vm.CanGoForward);
        Assert.False(vm.CanGoBack);
        Assert.Equal(0, session.Submissions);
    }

    [AvaloniaFact]
    public async Task DomainRemovedReplacedOrRevokedTargetNeverSelectsAnotherService()
    {
        var session = new DomainSession();
        var vm = await OpenDomain(session);
        var f = session.Frame!;
        vm.Navigate(new(DomainArea.Realm, 3, 1));
        Assert.True(vm.InspectTarget(103));
        var window = new ModuleTestWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        session.Frame = f with { Services = f.Services.Remove(103), Samples = f.Samples.Remove(103),
            Advice = f.Advice.Remove(103), SampleSequence = f.SampleSequence + 1 };
        await vm.Tick();
        Assert.Null(vm.Services.Selected);
        Assert.True(vm.ServiceUnavailable);
        Assert.False(vm.ShowActions);
        Assert.False(vm.InspectTarget(103));
        Assert.Null(vm.Services.Detail);
        Render(window, "domain-removed-860");
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
            x => x.IsEffectivelyVisible && x.Text == "Vybraná služba už není dostupná");
        session.Frame = f;
        await vm.Tick();
        Assert.True(vm.ServiceUnavailable);
        Assert.Null(vm.Services.Selected);
        vm.AllServicesCommand.Execute(null);
        Assert.False(vm.ServiceUnavailable);
        Assert.True(vm.InspectTarget(103));
        session.Frame = f with { Services = f.Services.SetItem(103, f.Services[103] with { InstanceId = 9 }) };
        await vm.Tick();
        Assert.True(vm.ServiceUnavailable);
        Assert.Null(vm.Services.Selected);
        vm.OpenModule(0);
        Assert.True(vm.InspectTarget(103));
        session.VisibleGroups = [0, 2];
        await vm.Tick();
        Assert.Null(vm.Services.Selected);
        Assert.False(vm.InspectTarget(103));
        Assert.DoesNotContain(vm.Services.AllServices, r => r.GroupId == 1);
        Assert.DoesNotContain(vm.Trail(), x => x.Label == "Lapiris");
        vm.Traverse(false);
        Assert.Null(vm.Services.Selected);
        Assert.False(vm.ShowActions);
        Assert.Equal(0, session.Submissions);
        window.Close();
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task DomainChannelProblemSurvivesServerSwitchAndReadUntilEvidenceChanges()
    {
        var session = new DomainSession();
        var frame = session.Frame!;
        session.Frame = frame with { Samples = frame.Samples.SetItem(101, frame.Samples[101] with
            { RegisteredMaps = [new(1, 328, 17) { Channels = [1, 2] }] }) };
        var vm = await OpenDomain(session);
        NotificationEntry Warning() => Assert.Single(vm.Notifications.Center.Entries, x => x.Kind == NotificationKind.Channel);
        var first = Warning();
        Assert.Equal(1, first.Group);
        Assert.Equal(3, first.Channel);
        vm.Notifications.Center.Read();
        var window = new ModuleTestWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        Render(window, "domain-active-860");
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
            x => x.IsEffectivelyVisible && x.Text == "Ke kontrole");
        ClickDomain(window, "world2");
        await vm.Tick();
        Assert.Equal(first.Id, Warning().Id);
        Assert.False(Warning().Unread);
        vm.Notifications.IsOpen = true;
        vm.Notifications.OpenCommand.Execute(Warning());
        Assert.Equal(new DomainRoute(DomainArea.Realm, 1, 1, Channel: 3), vm.Route);
        vm.Traverse(false);
        Assert.Equal(new DomainRoute(DomainArea.Realm, Group: 2), vm.Route);
        session.VisibleGroups = [0, 2];
        await vm.Tick();
        Assert.Empty(vm.Realms.Conflicts);
        Assert.DoesNotContain(vm.Notifications.Center.Entries, x => x.Kind == NotificationKind.Channel);
        Assert.False(vm.CanGoForward);
        Assert.Equal(0, session.Submissions);
        window.Close();
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task DomainNavigationKeepsMapNumberWhenBothParentsAreLong()
    {
        var f = RealmFrame();
        var session = new RealmSession
        {
            Frame = f with { Groups = f.Groups.SetItem(1, "Lapiris – evropský server pro hráče na turnaji") },
            SupportsRealms = false
        };
        var vm = new Workspace { EnvironmentName = "Praha-01 – evropská produkční instance" };
        await vm.Attach(session);
        vm.StartHome();
        vm.OpenModule(7);
        Assert.True(vm.InspectTarget(103));
        var window = new ModuleTestWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        Render(window, "domain-long-860");
        var controls = window.GetVisualDescendants().ToArray();
        var label = Assert.Single(controls.OfType<TextBlock>(), x => x.Name == "currentLocation");
        Assert.Equal("Mapová služba 1", label.Text);
        Assert.DoesNotContain(label.TextLayout.TextLines, line => line.HasCollapsed);
        var button = Assert.Single(controls.OfType<Button>(), b => b.Name == "overflow" && b.IsEffectivelyVisible);
        ClickDomain(window, "overflow");
        var menu = Assert.IsType<MenuFlyout>(button.Flyout);
        var entries = RenderMenu(menu, "breadcrumb-open");
        Assert.Equal(vm.Trail().Select(c => c.Label), entries.Select(x => x.Header?.ToString()));
        Assert.True(entries[^1].IsChecked);
        Assert.False(entries[^1].IsEnabled);
        menu.Hide();
        ClickDomain(window, "goBack");
        Assert.Equal(new DomainRoute(DomainArea.Instance), vm.Route);
        window.Close();
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task DomainConfirmationDoesNotFollowAReassignedIdBetweenTicks()
    {
        var session = new RealmSession { Frame = RealmFrame() };
        var vm = new Workspace();
        await vm.Attach(session);
        vm.StartHome();
        vm.OpenModule(7);
        Assert.True(vm.InspectTarget(103));
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        Assert.True(vm.Reviewing);
        vm.Parent();
        vm.Traverse(false);
        vm.OpenModule(4);
        Assert.Equal(0, vm.Page);
        var f = session.Frame!;
        session.Frame = f with { Services = f.Services.SetItem(103, f.Services[103] with { InstanceId = 2 }) };
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        Assert.False(vm.Reviewing);
        Assert.Equal(0, session.Submissions);
        await vm.Tick();
        Assert.True(vm.ServiceUnavailable);
        vm.Traverse(false);
        Assert.False(vm.CanGoForward);
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task DomainChannelNumbersAreLocalAndStaleReportsCannotProveAbsence()
    {
        var session = new DomainSession();
        var f = session.Frame!;
        var report = new WorldMapRegistration(1, 328, 17) { Channels = [1, 2] };
        session.Frame = f with
        {
            Services = f.Services.Add(203, f.Services[103] with { Id = 203, GroupId = 2 }),
            Samples = f.Samples.SetItem(101, f.Samples[101] with { RegisteredMaps = [report] })
                .SetItem(201, f.Samples[201] with { RegisteredMaps = [report] })
                .Add(203, f.Samples[103] with { ServiceId = 203 })
        };
        var vm = await OpenDomain(session);
        NotificationEntry[] Alerts() => vm.Notifications.Center.Entries.Where(x => x.Kind == NotificationKind.Channel)
            .OrderBy(x => x.Group).ToArray();
        var alerts = Alerts();
        Assert.Equal(2, alerts.Length);
        Assert.All(alerts, x => Assert.Equal(3, x.Channel));
        Assert.NotEqual(alerts[0].Id, alerts[1].Id);
        vm.Notifications.Center.Read(alerts[0].Id);
        Assert.False(Alerts()[0].Unread);
        Assert.True(Alerts()[1].Unread);
        var current = session.Frame;
        session.Frame = current with { Samples = current.Samples.SetItem(101,
            current.Samples[101] with { ReceivedAt = current.ServerNow.AddSeconds(-6) }) };
        await vm.Tick();
        Assert.Equal(alerts[1].Id, Assert.Single(Alerts()).Id);
        Assert.True(vm.Realms.Unverified(1));
        Assert.False(vm.Realms.Unverified(2));
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task DomainProblemsRemainActionableAfterReadingTheBell()
    {
        var session = new DomainSession();
        var vm = await OpenDomain(session);
        session.Frame = Disconnect(Disconnect(session.Frame!, 11), 103);
        await vm.Tick();
        vm.Notifications.Center.Read();
        var window = new ModuleTestWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        Render(window, "domain-multiple-860");
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), x => x.IsEffectivelyVisible && x.Text == "2 problémy");
        ClickDomain(window, "reviewInstance");
        Render(window, "domain-issues-860");
        ClickDomain(window, "issue_service103");
        Assert.Equal(103u, vm.Services.Selected!.Id);
        ClickDomain(window, "goBack");
        ClickDomain(window, "issue_service11");
        Assert.Equal(11u, vm.Services.Selected!.Id);
        window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.Alt);
        window.KeyReleaseQwerty(PhysicalKey.ArrowUp, RawInputModifiers.Alt);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new DomainRoute(DomainArea.Instance, 2), vm.Route);
        Assert.Equal(0, session.Submissions);
        window.Close();
        await vm.Close();
    }
}
