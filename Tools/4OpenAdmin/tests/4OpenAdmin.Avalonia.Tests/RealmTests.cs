using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using System.Collections.Immutable;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    private static void ClickDomain(Window window, string id)
    {
        Dispatcher.UIThread.RunJobs();
        // Page and size changes can rebuild the toolbar during layout. Hit-test the settled frame.
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
        var b = Assert.Single(window.GetVisualDescendants().OfType<Button>(), x => x.Name == id && x.IsEffectivelyVisible);
        window.UpdateLayout();
        var point = b.TranslatePoint(new Point(b.Bounds.Width / 2, b.Bounds.Height / 2), window)!.Value;
        Assert.InRange(point.Y, 0, window.ClientSize.Height);
        var hit = window.InputHitTest(point) as Visual;
        Assert.True(hit == b || hit?.GetVisualAncestors().Contains(b) == true, $"Expected {id} at {point} but hit {hit}.");
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        if (!window.IsVisible) return; // Logging out closes this window during MouseUp.
        window.MouseMove(new Point(2, 2));
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private class RealmSession : ManagementSession, IRealmReader
    {
        public byte[]? VisibleGroups { get; set; }
        public bool AllowsRealmGroup(byte group) =>
            VisibleGroups?.Contains(group) ?? ((IServiceManagement)this).AllowsServiceGroup(group);
        public bool SupportsRealms { get; set; } = true;
        public TaskCompletionSource<RealmDirectory>? Pending;
        public int DirectoryReads;
        public Task<RealmDirectory> GetRealmAsync(byte group, CancellationToken token)
        {
            DirectoryReads++;
            return Pending?.Task ?? Task.FromResult(DirectoryFor(group));
        }
        internal RealmDirectory DirectoryFor(byte group) => new(group, group == 1 ? "Lapiris" : "Jih", Frame!.ServerNow,
            DirectoryState.Current, [new(1, "Kanál 1", 1, 200, 150, 164), new(2, "Kanál 2", 1, 200, 150, 108), new(3, "Kanál 3", 1, 200, 150, 56)],
            DirectoryState.Current, [new(18,1,1),new(103,1,1),new(106,1,1),new(109,1,1),new(110,1,1),new(605,1,1),
                new(713,1,1),new(714,1,1),new(805,1,1),new(810,1,1)]);
    }

    private static MonitoringFrame RealmFrame()
    {
        var f = RegistrationsFrame(new WorldMapRegistration(1, 328, 17) { Channels = [1, 2, 3] });
        var services = f.Services.Values.Where(x => x.Id is 101 or 103 or 201).Concat(new Service[]
        {
            new(11,0,2,1,1,"Login",4,"Connected") { Activity = ServiceActivity.Connections },
            new(12,0,5,1,1,"Patch",4,"Connected") { Activity = ServiceActivity.Connections },
            new(13,0,7,1,1,"TLog",4,"Connected") { Activity = ServiceActivity.LogEvents }
        }).ToImmutableDictionary(x => x.Id, x => x with { LinkGeneration = 3 });
        return f with
        {
            Groups = f.Groups.SetItem(1, "Lapiris"),
            Services = services,
            Samples = services.Values.ToImmutableDictionary(x => x.Id, x => f.Samples[101] with
            { ServiceId = x.Id, Users = 328, RegisteredMaps = x.Id == 101 ? f.Samples[101].RegisteredMaps : null }),
            Advice = services.Values.ToImmutableDictionary(x => x.Id, x => new ServiceAdvice(x.Id, Recommendation.Observe, PolicyReason.None, []))
        };
    }

    [Fact]
    public void ChannelEvidenceRequiresCompleteFreshRegistrationAndRespectsLoginThresholds()
    {
        var f = RealmFrame();
        var world = f.Services[101];
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.Single(RealmPanel.Hosting(f, world)!).Channels);
        Assert.Null(RealmPanel.Hosting(f with { ServerNow = f.ServerNow.AddSeconds(6) }, world));
        Assert.Null(RealmPanel.Hosting(f with { Source = MonitoringSource.Offline }, world));
        Assert.Null(RealmPanel.Hosting(f with
        {
            Samples = f.Samples.SetItem(101, f.Samples[101] with
            { RegisteredMaps = [new(1, 328, 17)] })
        }, world));
        var item = new RealmChannel(1, "", 1, 200, 150, 150);
        Assert.Equal("Volný", new ChannelInfo(item, null).Status);
        Assert.Equal("Vytížený", new ChannelInfo(item with { Users = 200 }, [1]).Status);
        Assert.Equal("Plný", new ChannelInfo(item with { Users = 201 }, [1]).Status);
        Assert.False(new ChannelInfo(item with { Status = 2 }, []).Conflict);
        Assert.True(new ChannelInfo(item, []).Conflict);
    }

    [AvaloniaFact]
    public async Task SelectedInstanceReadsWorldWithoutManagementAndDropsRevokedGroup()
    {
        var session = new RealmSession { Frame = RealmFrame(), Permissions = ["services.read", "agents.read"],
            SupportsServicePlans = false, AllowedServiceGroups = [0], VisibleGroups = [0, 1] };
        var vm = new Workspace();
        await vm.Attach(session);
        Assert.True(vm.Realms.Available);
        vm.ShowRealmCommand.Execute(null);
        await vm.Tick();
        Assert.Equal(7, vm.Page);
        Assert.Equal(1, Assert.Single(vm.Realms.Groups));
        Assert.Equal("Lapiris", vm.Realms.Directory!.Name);
        Assert.False(((IServiceManagement)session).AllowsServiceGroup(1));
        session.VisibleGroups = [0];
        await vm.Tick();
        Assert.False(vm.Realms.Available);
        Assert.Null(vm.Realms.Directory);
        Assert.Empty(vm.Realms.Points);
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task DirectoryCannotCrossSelectionOrPermissions()
    {
        var rights = new List<string> { "services.read" };
        var session = new RealmSession { Frame = RealmFrame(), Permissions = rights, Pending = new() };
        var vm = new Workspace { Page = 7 };
        await vm.Attach(session);
        var first = session.Pending;
        session.Pending = null;
        vm.ChooseRealm(2);
        first.SetResult(session.DirectoryFor(1));
        await vm.Tick();
        Assert.Equal(2, vm.Realms.Directory!.Group);
        Assert.DoesNotContain(vm.Realms.Rows, x => x.GroupId == 1);
        session.AllowedServiceGroups = [1];
        await vm.Tick();
        Assert.Equal(1, Assert.Single(vm.Realms.Groups));
        Assert.All(vm.Realms.Rows, x => Assert.Equal(1, x.GroupId));
        rights.Clear();
        await vm.Tick();
        Assert.False(vm.Realms.Available);
        Assert.Null(vm.Realms.Directory);
        Assert.Empty(vm.Realms.Points);
        Assert.Equal(4, vm.Page);
        Assert.Empty(vm.Services.AllServices);
        Assert.False(vm.CanGoBack);
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task ServerOverviewToChannelMapAndExistingServiceManagement()
    {
        var session = new RealmSession { Frame = RealmFrame() };
        var vm = new Workspace { EnvironmentName = "Praha-01", Page = 7 };
        var f = session.Frame;
        await vm.Attach(session);
        for (int i = 0; i <= 48; i++)
        {
            var now = f.ServerNow.AddMinutes(i);
            uint users = (uint)(220 + i * 2.25 + 82 * Math.Sin(i / 5d) * Math.Sin((48 - i) / 10d));
            session.Frame = f with
            {
                ServerNow = now,
                CapturedAt = now,
                SampleSequence = i + 2,
                Samples = f.Samples.ToImmutableDictionary(x => x.Key, x => x.Value with { ReceivedAt = now, Users = users })
            };
            await vm.Tick();
        }
        // Each simulated minute expires both directories, but a tick reads just one.
        // Refresh the other group at the same instant before testing the channel buttons.
        await vm.Tick();
        Assert.Equal(3, vm.Realms.Channels.Length);
        Assert.Equal(328u, vm.Realms.Players);
        Assert.Equal("Lapiris", vm.Realms.Name(1));
        var window = new ModuleTestWindow(vm);
        window.Show();
        void Click(string id) => ClickDomain(window, id);
        foreach (var (width, height) in new[] { (1380, 880), (1200, 800), (860, 650) })
        {
            window.Width = width;
            window.Height = height;
            Dispatcher.UIThread.RunJobs();
            Click("realmTab0");
            Render(window, "server-overview-" + width);
            Click("channel2");
            Render(window, "server-channels-" + width);
            Click("realmTab2");
            Render(window, "server-maps-" + width);
            Click("next");
            Click("prev");
            Click("mapService");
            Assert.Equal(0, vm.Page);
            Assert.True(vm.Services.Selected!.IsMap);
            Render(window, "server-services-" + width);
            Click("goBack");
            Assert.Equal(2, vm.Route.Tab);
        }
        Click("realmTab0");
        var current = session.Frame;
        session.Frame = current with
        {
            Samples = current.Samples.SetItem(101, current.Samples[101] with
            { RegisteredMaps = [new(1, 328, 17) { Channels = [1, 2] }] })
        };
        await vm.Tick();
        Assert.True(vm.Realms.Channels.Last().Conflict);
        Render(window, "server-warning");
        var warning = Assert.Single(vm.Notifications.Center.Entries, x => x.Kind == NotificationKind.Channel);
        await vm.Tick();
        Assert.Contains(warning, vm.Notifications.Center.Entries);
        vm.Notifications.IsOpen = true;
        vm.Notifications.OpenCommand.Execute(warning);
        Assert.False(vm.Notifications.IsOpen);
        Click("realmTab0");
        Click("reviewRealm");
        Render(window, "server-conflict");
        Click("host103");
        Assert.Equal(0, vm.Page);
        Assert.Equal(103u, vm.Services.Selected!.Id);
        Assert.Equal(0, session.Submissions);
        Render(window, "server-management");
        Click("goBack");
        Assert.Equal(7, vm.Page);
        var agent = Guid.NewGuid();
        var service = current.Services[103] with { AgentObserved = true, Binding = ServiceBinding.Observer(agent) };
        session.Frame = current with
        {
            Services = current.Services.SetItem(103, service),
            AgentServices = current.AgentServices.Add(103, new(103, agent, "Praha-01", AgentLink.Offline, AgentProcess.Unknown, null))
        };
        vm.Page = 7;
        await vm.Tick();
        Click("realmTab0");
        Assert.Equal(328u, vm.Realms.Players);
        Assert.DoesNotContain(vm.Notifications.Center.Entries, x => x.Kind == NotificationKind.Channel);
        Render(window, "server-agent");
        session.SupportsRealms = false;
        session.Generation++;
        session.Frame = current with { Generation = session.Generation };
        vm.Page = 7;
        await vm.Tick();
        Click("realmTab0");
        Assert.Empty(vm.Realms.Channels);
        Assert.Equal(328u, vm.Realms.Players);
        Render(window, "server-legacy");
        vm.Page = 7;
        session.Online = false;
        await vm.Tick();
        Assert.Null(vm.Realms.Directory);
        Assert.Null(vm.Realms.Players);
        Assert.DoesNotContain(vm.Notifications.Center.Entries, x => x.Kind == NotificationKind.Channel);
        Click("realmTab0");
        Render(window, "server-offline");
        window.Close();
    }
}
