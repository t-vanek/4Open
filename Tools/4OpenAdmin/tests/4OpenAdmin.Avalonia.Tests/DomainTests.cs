using System.Collections.Immutable;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    private sealed class DomainSession : RealmSession, IInstanceReader, IInfrastructureReader
    {
        private readonly Guid _node = Guid.NewGuid();
        public bool SupportsInstance => true;
        public bool SupportsInfrastructure { get; set; } = true;
        public int Inventories, Measurements;
        public TaskCompletionSource<InfrastructureOverview>? Delayed;
        public CancellationToken LastToken;
        public DomainSession()
        {
            Frame = RealmFrame();
            Permissions = ["services.read", "agents.read"];
            SupportsServicePlans = false;
            VisibleGroups = [0, 1, 2];
            AllowedServiceGroups = [0];
        }

        public InfrastructureOverview Reading()
        {
            var now = Frame!.ServerNow;
            const long gb = 1L << 30;
            double n = Frame.SampleSequence;
            return new("lab", new(0, _node, "Praha-01", AgentLink.Live, AgentProcess.Running, now), now,
                new(now, now.AddSeconds(5), "Linux", "6.1", "x64", true, 8, 456789,
                    32 + 11 * Math.Sin(n / 4) + 6 * Math.Sin(n), 32 * gb, (long)(13 * gb + gb * Math.Sin(n / 6)),
                    480 * gb, 310 * gb, (long)(2500000 + 500000 * Math.Sin(n / 3)), (long)(1100000 + 700000 * Math.Cos(n))));
        }

        public Task<InstanceSnapshot> GetInstanceAsync(CancellationToken token)
        {
            Inventories++;
            var data = Reading();
            return Task.FromResult(new InstanceSnapshot(new(_node, "lab", "Praha-01", 1, []),
                data.Agent, "0.5.4", null, data.CapturedAtUtc, data.Sample));
        }

        public Task<InfrastructureOverview> GetInfrastructureAsync(CancellationToken token)
        {
            Measurements++;
            LastToken = token;
            return Delayed?.Task ?? Task.FromResult(Reading());
        }

        public void Advance(int seconds, uint users = 328)
        {
            var now = Frame!.ServerNow.AddSeconds(seconds);
            Frame = Frame with
            {
                CapturedAt = now, ServerNow = now, SampleSequence = Frame.SampleSequence + 1,
                Samples = Frame.Samples.ToImmutableDictionary(x => x.Key,
                    x => x.Value with { ReceivedAt = now, Users = x.Key == 201 ? 136 : users })
            };
        }
    }

    [AvaloniaFact]
    public async Task DomainNavigationRestoresSelectionAndOpensServicesWithoutSubmitting()
    {
        var session = new DomainSession();
        session.Advance(0, 159);
        var vm = new Workspace();
        await vm.Attach(session);
        vm.StartHome();
        Assert.False(vm.CanGoBack);
        Assert.Equal(8, vm.Page);
        vm.OpenModule(7);
        for (var i = 0; i <= 36; i++)
        {
            session.Advance(60, (uint)(162 + 4.5 * i + 65 * Math.Sin(i / 4d)));
            await vm.Tick();
        }
        for (var i = 0; i < 32; i++)
        {
            session.Advance(2);
            await vm.Tick();
        }
        Assert.Equal(464u, vm.Home.Population.Total);
        Assert.Equal("Praha-01", vm.Home.Name);
        Assert.Equal(3, vm.Home.Shared.Count());
        Assert.True(session.Inventories < session.Measurements);
        var window = new ModuleTestWindow(vm);
        window.Show();
        void Click(string id) => ClickDomain(window, id);
        void Shot(string name) => Render(window, "domain-" + name + "-" + window.Width);
        foreach (var (width, height) in new[] { (1380, 880), (1200, 800), (860, 650) })
        {
            window.Width = width;
            window.Height = height;
            Dispatcher.UIThread.RunJobs();
            Click("instanceTab0");
            Shot("instance");
            Click("instanceTab1");
            Shot("servers");
            Click("serverCard1");
            Assert.Equal(new DomainRoute(DomainArea.Realm, Group: 1), vm.Route);
            Click("channel2");
            Assert.Equal<byte?>(2, vm.Route.Channel);
            Shot("channel");
            Click("goBack");
            Assert.Equal(0, vm.Route.Tab);
            Click("goForward");
            Assert.Equal<byte?>(2, vm.Route.Channel);
            Click("instance");
            Assert.Equal(DomainArea.Instance, vm.Route.Area);
            Click("shared11");
            Assert.Equal(0, vm.Page);
            Assert.Equal(11u, vm.Services.Selected!.Id);
            Assert.Equal(["Provozní konzole", "Praha-01", "Společné služby", "Přihlášení"], vm.Trail().Select(c => c.Label));
            Shot("shared");
            Click("goBack");
            Click("instanceTab3");
            Assert.Equal(DomainArea.Infrastructure, vm.Route.Area);
            Shot("infrastructure");
            Click("cpu");
            Shot("performance");
            Click("infraTab3");
            Shot("storage");
            Click("infraTab4");
            Shot("network");
            Click("infraTab2");
            Shot("processes");
            var domain = window.FindControl<DomainView>("Realm")!;
            if (width == 860)
            {
                domain.ScrollOffset = new(0, 12);
                Assert.True(domain.ScrollOffset.Y > 0);
            }
            var origin = domain.ScrollOffset;
            Click("process103");
            Assert.Equal(0, vm.Page);
            Assert.Equal(103u, vm.Services.Selected!.Id);
            Assert.Equal(["Provozní konzole", "Praha-01", "Herní servery", "Lapiris", "Služby", "Mapová služba 1"], vm.Trail().Select(c => c.Label));
            Shot("service");
            Click("goBack");
            Assert.Equal(new DomainRoute(DomainArea.Infrastructure, 2), vm.Route);
            Assert.Equal(origin, domain.ScrollOffset);
            Click("instance");
        }
        void Alt(PhysicalKey key)
        {
            window.KeyPressQwerty(key, RawInputModifiers.Alt);
            window.KeyReleaseQwerty(key, RawInputModifiers.Alt);
            Dispatcher.UIThread.RunJobs();
        }
        Click("world1");
        Alt(PhysicalKey.ArrowLeft);
        Assert.Equal(DomainArea.Instance, vm.Route.Area);
        Alt(PhysicalKey.ArrowRight);
        Assert.Equal(DomainArea.Realm, vm.Route.Area);
        Alt(PhysicalKey.Home);
        Assert.Equal(8, vm.Page);
        Click("instance");
        Assert.Equal(new DomainRoute(DomainArea.Instance), vm.Route);
        session.Online = false;
        await vm.Tick();
        Shot("offline");
        session.Online = true;
        session.VisibleGroups = [0];
        await vm.Tick();
        Shot("no-world");
        session.SupportsInfrastructure = false;
        await vm.Tick();
        Click("instanceTab3");
        Assert.Null(vm.Home.Sample);
        Shot("unavailable");
        Assert.Equal(0, session.Submissions);
        window.Close();
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task DomainDataExpiresAndCannotCrossARevocationOrGeneration()
    {
        var rights = new List<string> { "services.read", "agents.read" };
        var session = new DomainSession { Permissions = rights };
        var vm = new Workspace();
        await vm.Attach(session);
        vm.StartHome();
        vm.OpenModule(7);
        await vm.Tick();
        Assert.NotNull(vm.Home.Sample);
        Assert.NotNull(vm.Home.Instance);
        var pending = session.Delayed = new();
        var late = session.Reading();
        session.Advance(5);
        await vm.Tick();
        Assert.Null(vm.Home.Sample);
        var previous = session.LastToken;
        rights.Remove("agents.read");
        await vm.Tick();
        Assert.True(previous.IsCancellationRequested);
        pending.SetResult(late);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Assert.Null(vm.Home.Instance);
        Assert.Null(vm.Home.Infrastructure);
        Assert.Empty(vm.Home.History);
        Assert.False(vm.Home.CanMeasure);
        vm.Navigate(new(DomainArea.Realm, Group: 1));
        vm.Navigate(new(DomainArea.Infrastructure));
        session.VisibleGroups = [2];
        await vm.Tick();
        vm.Traverse(false);
        Assert.Equal(DomainArea.Instance, vm.Route.Area);
        Assert.Empty(vm.Home.Shared);
        Assert.Equal(2, Assert.Single(vm.Home.Population.ByGroup).Key);
        session.Frame = session.Frame! with { Generation = ++session.Generation };
        await vm.Tick();
        Assert.False(vm.CanGoForward);
        Assert.False(vm.CanGoBack);
        rights.Clear();
        await vm.Tick();
        Assert.False(vm.CanBrowse);
        Assert.Null(vm.Home.Frame);
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task DomainHomeWorksWithoutWorldAndRecoversAfterDisconnect()
    {
        var session = new DomainSession { VisibleGroups = [0] };
        var vm = new Workspace();
        await vm.Attach(session);
        vm.StartHome();
        vm.OpenModule(7);
        await vm.Tick();
        Assert.True(vm.CanBrowse);
        Assert.False(vm.Realms.Available);
        Assert.Null(vm.Home.Population.Total);
        Assert.NotNull(vm.Home.Sample);
        vm.Navigate(new(DomainArea.Infrastructure));
        session.Online = false;
        await vm.Tick();
        Assert.Null(vm.Home.Sample);
        Assert.Empty(vm.Home.History);
        session.Online = true;
        await vm.Tick();
        Assert.NotNull(vm.Home.Sample);
        Assert.Equal(DomainArea.Infrastructure, vm.Route.Area);
        await vm.Close();
    }
}
