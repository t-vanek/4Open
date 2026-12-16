using Avalonia.VisualTree;
using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using FourOpen.Admin.Client;
using FourOpen.Admin.Client.Discovery;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(FourOpen.Admin.Desktop.Tests.TestApp))]
namespace FourOpen.Admin.Desktop.Tests;

public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().WithInterFont().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public partial class WorkspaceTests
{
    private sealed class FakeResolver(bool multiple = false, AgentChoice[]? instances = null) : IControlServerResolver
    {
        public int Attempts { get; private set; }
        public string? DefaultProfile => multiple ? null : Profiles[0];
        public IReadOnlyList<string> Profiles { get; } = multiple ? ["Produkce", "Test"] : ["4Open • Produkce"];
        public Task<DiscoveryResult> DiscoverAsync(string? profile = null, CancellationToken cancellationToken = default)
        {
            Attempts++;
            return Task.FromResult(new DiscoveryResult(Profiles, profile == null ? null :
                new DiscoveredServer(profile, new Uri("https://control.example.org/")) { Instances = instances ?? [] }));
        }
    }

    private class FakeSession : IDesktopAdminSession
    {
        public long Generation { get; set; } = 1;
        public bool Online { get; set; } = true;
        public int Writes { get; private set; }
        public bool LoseReply { get; set; }
        public Task<SessionEnd> Completion { get; } = new TaskCompletionSource<SessionEnd>().Task;
        public IReadOnlyList<string> Permissions { get; set; } =
            ["services.read", "items.search", "announcements.send", "announcements.send.all", "game.operations.read.own"];
        public ClusterSnapshot? LiveSnapshot => Online ? new(1, DateTimeOffset.UtcNow, false,
            System.Collections.Immutable.ImmutableDictionary<byte, string>.Empty,
            System.Collections.Immutable.ImmutableDictionary<byte, string>.Empty,
            System.Collections.Immutable.ImmutableDictionary<byte, string>.Empty,
            System.Collections.Immutable.ImmutableDictionary<ServiceId, ServiceInfo>.Empty,
            System.Collections.Immutable.ImmutableDictionary<ServiceId, FourOpen.Admin.Client.ServiceSample>.Empty,
            System.Collections.Immutable.ImmutableDictionary<byte, FourOpen.Admin.Client.MachineSample>.Empty) : null;
        public Snapshot State { get; } = new(new(Guid.NewGuid(), 1), new(false, 0),
            [new(1, "Sever"), new(2, "Jih")], [], [new(1, "World"), new(2, "Relay"), new(3, "Map")],
            [new(101, 1, 1, 1, 1, "World 01", 1, "Connected"), new(102, 1, 2, 1, 1, "Relay 01", 1, "Connected"),
             new(103, 1, 3, 1, 1, "Map 01", 1, "Connected"), new(201, 2, 1, 1, 1, "World 02", 1, "Disconnected"),
             new(202, 2, 3, 1, 1, "Map 02", 1, "Connected")], new(Guid.NewGuid(), 1, [], []));
        public MonitoringFrame? Frame { get; set; }
        public MonitoringFrame ReadMonitoring()
        {
            var frame = Frame ?? MonitoringFrame.Create(State, Generation, DateTimeOffset.UtcNow)
                with { Source = MonitoringSource.Live };
            return Online ? frame : frame with { Source = MonitoringSource.Offline };
        }
        public Task<Health> ProbeAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<ClusterSnapshot> RefreshServicesAsync(CancellationToken token) => throw new NotSupportedException();
        public ValueTask DisposeAsync() { Online = false; return ValueTask.CompletedTask; }
        public Task<ItemSearchResult> FindItemsAsync(FindItemsQuery q, CancellationToken token) =>
            Task.FromResult(new ItemSearchResult(q.GroupId, [new(101, "Found",
                [q.ItemId == 12080 ? new(12080, 0, "") : new(77, 1, "Café")])]));
        public Task<AnnouncementPreview> PreviewAnnouncementAsync(PreviewAnnouncementQuery q, CancellationToken token) =>
            Task.FromResult(new AnnouncementPreview(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1), q.Text,
                q.AllGroups ? [new(1, 102, "Relay"), new(2, 202, "Map")] : [new(1, 102, "Relay")]));
        public Task<GameOperation> SendAnnouncementAsync(SendAnnouncementCommand cmd, CancellationToken token)
        {
            Writes++;
            if (LoseReply) throw new IOException();
            return GetGameOperationAsync(cmd.OperationId, token);
        }
        public Task<GameOperation> GetGameOperationAsync(Guid id, CancellationToken token) =>
            Task.FromResult(new GameOperation(id, "Sent", null, [new(new(1, 102, "Relay"), "Sent")]));
    }

    private class ManagementSession : FakeSession, IServiceManagement
    {
        public Guid OperatorId { get; init; } = Guid.NewGuid();
        public Uri Server { get; init; } = new("https://control.example.org/");
        public bool SupportsServicePlans { get; set; } = true;
        public AgentTarget? ControlTarget { get; init; }
        public IReadOnlyList<byte>? AllowedServiceGroups { get; set; }
        public ServiceActionPlan? Reviewed;
        public string? Rejection { get; init; }
        public bool InvalidPlan { get; init; }
        public int Submissions;
        public int Reads;
        public ServiceActionReport? Saved;
        public bool Missing;
        public bool VerificationPending;
        public ManagementSession()
        {
            Permissions = ["services.read", "services.start", "services.stop", "services.reconnect",
                "services.restart-policy.write", "operations.read.own", "services.autostart.write"];
            var frame = ReadMonitoring();
            Frame = frame with { Services = frame.Services.Values.Select(s => s with
            {
                ControlMode = "Managed", RestartEnabled = true, RestartPersisted = true, StatusCode = 4,
                LinkGeneration = 3
            }).ToImmutableDictionary(s => s.Id) };
        }

        public virtual Task<ServiceActionPlan> PreviewServiceActionAsync(ServiceActionQuery q, CancellationToken token)
        {
            var frame = ReadMonitoring();
            var group = q.ServiceId == 101 && q.Action == "Stop" && frame.Services[101].ControlMode == "Managed";
            var world = frame.Services.GetValueOrDefault(q.ServiceId);
            var impact = q.Agent != null && q.Action is "Stop" or "Restart" && world?.TypeId == (byte)InstanceServiceKind.World;
            var targets = frame.Services.Values.Where(s => q.ServiceId == 0 || q.ServiceId == s.Id || group && s.GroupId == 1 ||
                    impact && s.GroupId == world!.GroupId && s.TypeId == (byte)InstanceServiceKind.Map)
                .OrderBy(s => s.Id).Select(s => new ServiceActionTarget(s.Id, s.Name, s.GroupId, s.StatusCode,
                    s.ControlMode == "Managed", s.RestartEnabled == true, s.RestartPersisted == true, s.LinkState == "Connected", 3,
                    s.Binding?.RegisteredId ?? Guid.NewGuid(), s.Binding?.ProcessIdentity ?? Guid.NewGuid(),
                    s.Id == 102 || s.Activity != ServiceActivity.Players ? null :
                        q.Agent == null ? 125u : frame.Samples.GetValueOrDefault(s.Id)?.Users, frame.ServerNow)
                    {
                        Container = s.ControlMode == "Docker" ? s.HostLabel : null, Activity = s.Activity,
                        Connections = s.Activity == ServiceActivity.Connections ? frame.Samples.GetValueOrDefault(s.Id)?.Sessions : null
                    }).ToArray();
            Reviewed = new(Guid.NewGuid(), frame.Cursor.ServerEpoch, frame.ServerNow.AddSeconds(30), q.ServiceId,
                q.Action, q.Enabled, frame.AutoStart, group, targets, 45) { Agent = q.Agent, Automation = frame.Services.GetValueOrDefault(q.ServiceId)?.Automation };
            return Task.FromResult(Reviewed);
        }

        public virtual Task<Operation> ExecuteServiceActionAsync(ConfirmServiceAction cmd, CancellationToken token)
        {
            Submissions++;
            if (Rejection != null) throw new ControlException(Rejection);
            var now = Frame!.ServerNow;
            var partial = Reviewed!.WholeGroup;
            Saved = new(new(cmd.OperationId, partial ? "Partial" : "Applied", null, partial ? "RestartNotPersisted" : null),
                Reviewed, now, now.AddSeconds(30), now,
                partial ? [new(101, "Stop", true, null), new(103, "DisableRestart", true, false)] : []);
            if (VerificationPending)
            {
                // A window timer may read this report before the test advances verification.
                // The completion time of an already applied command must stay immutable.
                var completed = now.AddSeconds(3);
                Saved = Saved with
                {
                    CompletedUtc = completed,
                    Verification = new(cmd.OperationId, Reviewed.ServiceId, ServiceReadiness.Pending, [], completed)
                };
            }
            if (LoseReply) throw new IOException();
            return Task.FromResult(Saved.Result);
        }

        public Task<Operation> GetOperationAsync(Guid id, CancellationToken token)
        {
            LegacyReads++;
            Assert.Equal(Saved!.Result.OperationId, id);
            return Task.FromResult(Saved.Result);
        }

        public int LegacyReads;
        public Task<ServiceActionReport> GetServiceActionReportAsync(Guid id, CancellationToken token)
        {
            Reads++;
            if (InvalidPlan) throw new ControlException("InvalidPlan");
            if (Missing) throw new ControlException("NotFound");
            Assert.Equal(Saved!.Result.OperationId, id);
            return Task.FromResult(Saved);
        }
    }

    [AvaloniaFact]
    public async Task WorldConfirmationIsBoundToSelectionGenerationAndServerClock()
    {
        var session = new ManagementSession();
        var vm = new Workspace { JournalRoot = Directory.CreateTempSubdirectory().FullName };
        await vm.Attach(session);
        vm.Endpoint = "https://control.example.org";
        var window = new MainWindow(vm) { Width = 1200, Height = 820 };
        window.Show();
        vm.Services.Selected = vm.Services.Rows.First();
        Assert.True(vm.CanStop);
        Assert.False(vm.CanStart);
        Render(window, "monitor-actions");
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        Assert.True(vm.Reviewing);
        Assert.Contains("Sever", vm.ReviewTitle);
        Assert.Contains(vm.ReviewRows, row => row.Service.Contains("Map 01"));
        Assert.Single(vm.ReviewRows, row => row.Stopping);
        Assert.Equal(3, vm.ReviewRows.Count(r => r.Restart == "Vypne se"));
        Assert.Contains("1 proces", vm.ReviewSummary);
        Assert.DoesNotContain(vm.ReviewRows, row => row.Service.Contains("Map 02"));
        Render(window, "monitor-confirm");
        vm.Services.Selected = vm.Services.Rows[1];
        Assert.False(vm.Reviewing);
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        await vm.PreviewServiceCommand.ExecuteAsync("Reconnect");
        session.Generation = 2;
        session.Frame = session.Frame! with { Generation = session.Generation };
        await vm.Tick();
        Assert.False(vm.Reviewing);
        Assert.Null(vm.Services.Selected);
        Assert.True(vm.InspectTarget(101));
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        Assert.True(vm.Reviewing);
        session.Frame = session.Frame! with { ServerNow = session.Frame.ServerNow.AddSeconds(31) };
        await vm.Tick();
        Assert.False(vm.Reviewing);
        Assert.True(vm.ReviewExpired);
        Press(window, PhysicalKey.Escape);
        Assert.True(vm.ManagingService);
        Press(window, PhysicalKey.Escape);
        Assert.False(vm.PanelOpen);
        await vm.PreviewServiceCommand.ExecuteAsync("AutoStart");
        Assert.True(vm.Reviewing);
        session.Online = false;
        await vm.Tick();
        Assert.False(vm.Reviewing);
        Assert.False(vm.CanStop);
        Assert.Equal(0, session.Submissions);
        window.Close();
    }

    [AvaloniaFact]
    public async Task LostReplyIsRecoveredByOwnerAfterRestartWithoutResubmission()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var first = new ManagementSession { LoseReply = true };
        var vm = new Workspace { JournalRoot = root };
        await vm.Attach(first);
        vm.Services.Selected = vm.Services.Rows.First();
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        Assert.Equal(1, first.Submissions);
        Assert.True(Assert.Single(vm.History).Pending);
        await vm.Close();
        var foreign = new Workspace { JournalRoot = root };
        await foreign.Attach(new ManagementSession());
        Assert.Empty(foreign.History);
        await foreign.Close();
        var recovered = new Workspace { JournalRoot = root };
        var next = new ManagementSession { OperatorId = first.OperatorId, Saved = first.Saved, Missing = true };
        await recovered.Attach(next);
        Assert.True(Assert.Single(recovered.History).Pending);
        next.Missing = false;
        next.Frame = next.Frame! with { ServerNow = next.Frame.ServerNow.AddSeconds(2) };
        await recovered.Tick();
        var row = Assert.Single(recovered.History);
        Assert.Equal("Partial", row.Status);
        Assert.Contains("Map 01", row.Detail);
        Assert.Contains("zápis selhal", row.Detail);
        Assert.Equal(0, next.Submissions);
        Assert.Equal(2, next.Reads);
        Assert.Equal(0, next.LegacyReads);
        Assert.Empty(new ServiceJournal(root, next).Read());
        recovered.Page = 3;
        var window = new MainWindow(recovered);
        window.Show();
        Render(window, "monitor-partial");
        window.Close();
        await recovered.Close();
    }

    [AvaloniaFact]
    public async Task FreshGenerationAndMatchingSampleRequiredToConfirmResponse()
    {
        var vm = new Workspace { JournalRoot = Directory.CreateTempSubdirectory().FullName };
        var session = new ManagementSession();
        await vm.Attach(session);
        vm.Services.Selected = vm.Services.Rows.First();
        await vm.PreviewServiceCommand.ExecuteAsync("Reconnect");
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        await vm.Tick();
        var f = session.Frame!;
        var sample = new FourOpen.Orchestrator.Contracts.V2.ServiceSample(101, f.ServerNow, 1, 0, 0, 0, null, 2, 0, null);
        session.Frame = f with { Services = f.Services.SetItem(101, f.Services[101] with { LinkGeneration = 4 }),
            Samples = f.Samples.SetItem(101, sample with { LinkGeneration = 3 }) };
        await vm.Tick();
        Assert.True(Assert.Single(vm.History).Pending);
        session.Frame = session.Frame with { Samples = f.Samples.SetItem(101, sample with { LinkGeneration = 4 }) };
        await vm.Tick();
        Assert.False(Assert.Single(vm.History).Pending);
        Assert.Contains("odpovědělo", vm.History[0].Detail);
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task OlderHostKeepsMonitoringWithoutManagement()
    {
        var vm = new Workspace();
        var session = new ManagementSession { SupportsServicePlans = false };
        await vm.Attach(session);
        vm.Services.Selected = vm.Services.Rows.First();
        Assert.True(vm.Live);
        Assert.False(vm.CanAuto);
        Assert.False(vm.CanStop);
        Assert.Contains("aktualizujte Orchestrator", vm.StopHint);
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        Assert.Null(session.Reviewed);
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task UnknownDoesNotBecomeAppliedAfterHealthyTelemetryOrAnotherTick()
    {
        var vm = new Workspace { JournalRoot = Directory.CreateTempSubdirectory().FullName };
        var session = new ManagementSession { LoseReply = true };
        await vm.Attach(session);
        vm.Services.Selected = vm.Services.Rows.First();
        await vm.PreviewServiceCommand.ExecuteAsync("Reconnect");
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        session.Saved = session.Saved! with { Result = session.Saved.Result with { State = "Unknown", ReasonCode = "CheckService" } };
        await vm.Tick();
        var frame = session.Frame!;
        session.Frame = frame with { Services = frame.Services.SetItem(101, frame.Services[101] with { LinkGeneration = 4 }),
            Samples = frame.Samples.SetItem(101, new(101, frame.ServerNow, 1, 0, 0, 0, null, 2, 0, null) { LinkGeneration = 4 }) };
        await vm.Tick();
        Assert.Equal("Unknown", Assert.Single(vm.History).Status);
        Assert.Equal(1, session.Reads);
        Assert.Equal(1, session.Submissions);
        await vm.Close();
    }

    private static void Press(Window window, PhysicalKey key)
    {
        window.KeyPressQwerty(key, RawInputModifiers.None);
        if (window.IsVisible) window.KeyReleaseQwerty(key, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void Render(Window window, string name)
    {
        window.UpdateLayout();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("ADMIN_TEST_FRAMES") is { } path)
            frame.Save(Path.Combine(path, name + ".png"));
    }

    [AvaloniaFact]
    public async Task MonitoringKeepsSelectionFiltersAndHistoricalValues()
    {
        var vm = new Workspace { EnvironmentName = "4Open • Test", Endpoint = "https://control.example.org" };
        var window = new MainWindow(vm) { Width = 1260, Height = 850 };
        window.Show();
        var session = new FakeSession();
        var now = DateTimeOffset.UtcNow;
        var source = session.ReadMonitoring();
        var services = source.Services.Values.Append(new Service(203, 2, 3, 3, 2, "Map 03", 4, "Connected"))
            .Select(s => s with { ControlMode = "Managed", StatusCode = 4, LinkGeneration = 7,
                MachineId = 2, ConnectedAtUtc = now.AddHours(-1) }).ToImmutableDictionary(s => s.Id);
        var samples = services.Values.ToImmutableDictionary(s => s.Id, s =>
            new FourOpen.Orchestrator.Contracts.V2.ServiceSample(s.Id,
                now.AddSeconds(s.Id switch { 202 => -180, 201 => -120, _ => -1 }),
                1, s.Id switch { 101 => 248, 102 => 0, 103 => 120, 202 => 128, _ => 36 },
                1, 154, now, 9, 1, now) { LinkGeneration = 7 });
        var frame = session.Frame = source with { Services = services, Samples = samples,
            Machines = ImmutableDictionary<byte, string>.Empty.Add(2, "SRV-02"), CapturedAt = now, ServerNow = now };
        await vm.Attach(session);
        window.UpdateLayout();
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "ServiceList");
        var model = vm.Services;
        Assert.Equal(6, model.Rows.Count);
        var map = model.Rows.Single(x => x.Id == 202);
        Assert.Equal("Bez odezvy", map.Status);
        Assert.Equal("—", map.Players);
        Assert.Equal("0", model.Rows.Single(x => x.Id == 102).Players);
        list.SelectedItem = map;
        Render(window, "monitor-live");
        Assert.Equal("128", model.Detail!.Players);
        model.OnlyProblems = true;
        Assert.Equal(2, model.Rows.Count);
        model.Group = "2 · Jih";
        model.Type = "Map";
        Assert.Same(map, Assert.Single(model.Rows));
        model.ResetCommand.Execute(null);
        model.Query = "Odpojeno";
        Assert.Equal(201u, Assert.Single(model.Rows).Id);
        model.Query = "";
        model.State = "Odpojeno";
        Assert.Equal(201u, Assert.Single(model.Rows).Id);
        model.ResetCommand.Execute(null);
        list.SelectedItem = map;
        session.Frame = frame with { ServerNow = now.AddSeconds(47) };
        session.Online = false;
        await vm.Tick();
        Assert.Same(map, model.Selected);
        Assert.All(model.Rows, r => Assert.False(r.Good));
        Assert.DoesNotContain("před", map.Reply);
        Assert.Contains("47 s", model.Message);
        Render(window, "monitor-offline");
        session.Online = true;
        session.Frame = frame;
        await vm.Tick();
        window.Width = 860;
        window.Height = 650;
        Render(window, "monitor-small");
        Assert.Same(map, model.Selected);
        Assert.False(list.IsEffectivelyVisible);
        Press(window, PhysicalKey.Escape);
        Assert.Null(model.Selected);
        Assert.True(list.IsEffectivelyVisible);
        Assert.NotNull(list.ContainerFromItem(map));
        var toggle = window.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>()
            .Single(x => x.Name == "FilterButton");
        toggle.IsChecked = true;
        Render(window, "monitor-filters");
        Assert.True(window.GetVisualDescendants().OfType<ComboBox>().Count(x => x.IsEffectivelyVisible) >= 3);
        toggle.IsChecked = false;
        list.SelectedItem = map;
        session.Frame = frame with { Services = services.SetItem(202, services[202] with { LinkGeneration = 8, ConnectedAtUtc = now }) };
        await vm.Tick();
        Assert.Equal("Čekání", map.Status);
        Assert.Equal("128", model.Detail!.Players);
        session.Frame = frame with { Services = services.Remove(202) };
        await vm.Tick();
        Assert.Null(model.Detail);
        await vm.LogoutCommand.ExecuteAsync(null);
        Assert.Empty(model.Rows);
        window.Close();
    }

    [AvaloniaFact]
    public async Task LargeListOnlyRealizesTheViewport()
    {
        var vm = new Workspace();
        var window = new MainWindow(vm);
        window.Show();
        var session = new FakeSession();
        var frame = session.ReadMonitoring();
        var services = Enumerable.Range(1, 200).Select(i =>
            new Service((uint)i, 1, 3, (byte)i, 1, $"Map {i:000}", 4, "Connected")).ToImmutableDictionary(x => x.Id);
        session.Frame = frame with { Services = services };
        await vm.Attach(session);
        Render(window, "monitor-large");
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "ServiceList");
        Assert.Equal(200, list.ItemCount);
        Assert.InRange(list.GetVisualDescendants().OfType<ListBoxItem>().Count(), 1, 30);
        list.ScrollIntoView(179);
        window.UpdateLayout();
        Assert.NotNull(list.ContainerFromIndex(179));
        list.SelectedIndex = 179;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var selected = list.SelectedItem;
        Assert.NotNull(selected);
        await vm.Tick();
        window.UpdateLayout();
        Assert.Same(selected, list.SelectedItem);
        var rail = window.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == "RailItems" && c.IsEffectivelyVisible);
        Assert.Equal(200, rail.ItemCount);
        Assert.InRange(rail.GetRealizedContainers().Count(), 1, 30);
        Assert.NotNull(rail.ContainerFromItem(selected));
        vm.Services.Query = "Map 180";
        Assert.Same(selected, Assert.Single(vm.Services.Rows));
        window.Close();
    }

    [AvaloniaFact]
    public async Task ScreenAndPermissionsFollowTheSingleSession()
    {
        var resolver = new FakeResolver();
        var session = new FakeSession();
        int calls = 0;
        Window? active = null;
        var coordinator = new AuthenticationCoordinator(w => active = w, () =>
            new LoginViewModel(() => resolver, async (server, user, password, prompt, token) =>
            {
                calls++;
                Assert.Equal("4Open • Produkce", server.Name);
                Assert.Equal("alice", user);
                Assert.Equal("sample", password);
                Assert.Equal("123456", await prompt(token));
                return session;
            }));
        var login = coordinator.CreateLogin();
        login.Show();
        var model = (LoginViewModel)login.DataContext!;
        Render(login, "login");
        Assert.NotNull(login.FindControl<Image>("Banner")!.Source);
        Assert.Null(login.FindControl<TextBox>("Address"));
        Assert.True(model.Verified);
        Assert.Equal(0, calls);
        var passwordBox = login.FindControl<TextBox>("PasswordBox")!;
        var otpBox = login.FindControl<TextBox>("OtpBox")!;
        var userBox = login.FindControl<TextBox>("Operator")!;
        Assert.False(userBox.IsUndoEnabled);
        Assert.False(passwordBox.IsUndoEnabled);
        Assert.False(otpBox.IsUndoEnabled);
        Assert.False(otpBox.IsEffectivelyVisible);
        Assert.NotEqual(default, passwordBox.PasswordChar);
        Assert.True(userBox.IsFocused);
        login.KeyTextInput("alice");
        Press(login, PhysicalKey.Tab);
        Assert.True(passwordBox.IsFocused);
        login.KeyTextInput("sample");
        Press(login, PhysicalKey.Enter);
        Render(login, "mfa");
        Assert.True(model.WaitingForMfa);
        Assert.True(otpBox.IsFocused);
        Assert.True(string.IsNullOrEmpty(passwordBox.Text));
        login.KeyTextInput("123");
        Press(login, PhysicalKey.Enter);
        Assert.True(model.WaitingForMfa);
        Assert.NotEmpty(model.Message);
        otpBox.Text = "123456";
        Press(login, PhysicalKey.Enter);
        await model.LoginCommand.ExecutionTask!;
        Assert.True(string.IsNullOrEmpty(otpBox.Text));
        Assert.False(login.IsVisible);
        var window = Assert.IsType<MainWindow>(active);
        var vm = (Workspace)window.DataContext!;
        Assert.True(vm.SignedIn);
        Assert.Equal(1, calls);
        Assert.Equal(5, vm.Services.Rows.Count);
        Assert.Equal(8, vm.Page);
        vm.OpenModule(0);
        Render(window, "services");
        vm.Page = 1;
        vm.ItemGroup = vm.TargetGroups.First();
        vm.ItemId = "77";
        await vm.FindCommand.ExecuteAsync(null);
        Assert.Equal("Café", Assert.Single(vm.Matches).Name);
        Render(window, "items");
        vm.ItemId = "12080";
        await vm.FindCommand.ExecuteAsync(null);
        var unnamed = Assert.Single(vm.Matches);
        Assert.Equal("12080", unnamed.Id);
        Assert.Equal("Bez názvu", unnamed.Name);
        Render(window, "items-unnamed");
        vm.Page = 2;
        vm.AllGroups = true;
        vm.Text = "Restart serveru za 15 minut.";
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.True(vm.Ready);
        Render(window, "preview");
        Assert.True(window.FindControl<Button>("Confirm")!.IsEffectivelyEnabled);
        vm.Text = "Restart";
        Assert.False(vm.Ready);
        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal(0, session.Writes);
        vm.AllGroups = false;
        Assert.Null(vm.AnnouncementGroup);
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.False(vm.Ready);
        vm.AnnouncementGroup = vm.TargetGroups.First();
        await vm.PreviewCommand.ExecuteAsync(null);
        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal(1, session.Writes);
        Render(window, "operations");
        await vm.LogoutCommand.ExecuteAsync(null);
        Assert.Empty(vm.Services.Rows);
        var next = Assert.IsType<LoginWindow>(active);
        Assert.NotSame(login, next);
        Assert.Equal(2, resolver.Attempts);
        Assert.Equal(1, calls);
        var name = next.FindControl<TextBox>("Operator")!;
        Assert.True(string.IsNullOrEmpty(name.Text));
        Assert.False(name.CanUndo);
        next.Close();
    }

    [AvaloniaFact]
    public async Task CompactWindowKeepsNavigationAndReadOnlyState()
    {
        var vm = new Workspace();
        var window = new MainWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        var session = new FakeSession();
        await vm.Attach(session);
        Assert.True(window.FindControl<ApplicationShell>("NavigationBar")!.IsEffectivelyVisible);
        MenuFlyout OpenTools()
        {
            ClickDomain(window, "modules");
            var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.Name == "modules");
            var flyout = Assert.IsType<MenuFlyout>(button.Flyout);
            Assert.True(flyout.IsOpen);
            return flyout;
        }
        var tools = OpenTools();
        Assert.Contains(tools.Items.OfType<MenuItem>(), x => x.Name == "goto_module1");
        tools.Hide();
        var views = new[] { "ServicesView", "ItemsView", "AnnouncementView", "HistoryView" };
        for (var i = 0; i < views.Length; i++)
        {
            vm.OpenModule(i);
            window.UpdateLayout();
            Assert.Equal(i, vm.Page);
            foreach (var name in views)
                Assert.Equal(views[i] == name, window.FindControl<Grid>(name)!.IsEffectivelyVisible);
        }
        vm.OpenModule(0);
        vm.Services.Query = "rELay";
        Assert.Equal("Relay 01", Assert.Single(vm.Services.Rows).Name);
        vm.Services.Query = "Jih";
        Assert.Equal(2, vm.Services.Rows.Count);
        vm.Services.Query = "99999";
        Assert.Empty(vm.Services.Rows);
        vm.Services.Query = "";
        Render(window, "services-small");
        vm.OpenModule(2);
        vm.AnnouncementGroup = vm.TargetGroups.First();
        vm.Text = "Restart serveru za 15 minut.";
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.Single(vm.Recipients);
        Render(window, "single-small");
        session.Online = false;
        await vm.Tick();
        Render(window, "offline-small");
        Assert.Empty(vm.Recipients);
        Assert.False(window.FindControl<Button>("Confirm")!.IsEffectivelyEnabled);
        await vm.LogoutCommand.ExecuteAsync(null);
        await vm.Attach(new FakeSession { Permissions = ["services.read"] });
        Render(window, "restricted-small");
        tools = OpenTools();
        Assert.DoesNotContain(tools.Items.OfType<MenuItem>(), x => x.Name is "goto_module1" or "goto_module2" or "goto_module3");
        tools.Hide();
        foreach (var page in new[] { 1, 2, 3 })
        {
            Assert.False(vm.Allowed(page));
            vm.OpenModule(page);
            Assert.Equal(0, vm.Page);
        }
        window.Close();
    }

    [AvaloniaFact]
    public async Task ChoiceDoesNotPostCredentialsAndSwitchingClearsSecrets()
    {
        var resolver = new FakeResolver(true);
        var attempts = 0;
        var vm = new LoginViewModel(() => resolver, (_, _, _, _, _) =>
        {
            attempts++;
            throw new ControlException("InvalidCredentials");
        });
        var window = new LoginWindow(vm);
        window.Show();
        Render(window, "profiles");
        Assert.False(window.FindControl<Button>("Verify")!.IsEffectivelyEnabled);
        Assert.False(vm.Verified);
        Assert.True(window.FindControl<ComboBox>("EnvironmentPicker")!.IsEffectivelyVisible);
        vm.EnvironmentName = "Test";
        await vm.DiscoverCommand.ExecuteAsync(null);
        Assert.True(vm.Verified);
        Assert.Equal(0, attempts);
        vm.OperatorName = "alice";
        vm.Password = "sample";
        vm.Otp = "012345";
        await vm.LoginCommand.ExecuteAsync(null);
        Assert.Equal(1, attempts);
        Assert.Empty(vm.Password);
        Assert.Empty(vm.Otp);
        Assert.False(vm.SigningIn);
        Assert.DoesNotContain("sample", vm.Message);
        Render(window, "login-denied");
        vm.Password = "next";
        vm.Otp = "012345";
        vm.ChangeEnvironmentCommand.Execute(null);
        Assert.Empty(vm.Password);
        Assert.Empty(vm.Otp);
        Assert.False(vm.Verified);
        Assert.Empty(vm.OperatorName);
        await vm.LoginCommand.ExecuteAsync(null);
        Assert.Equal(1, attempts);
        window.Close();
    }

    [AvaloniaFact]
    public async Task DoubleClickDoesNotCancelAndDenialRestoresFocus()
    {
        var pending = new TaskCompletionSource<IDesktopAdminSession>();
        CancellationToken attempt = default;
        var model = new LoginViewModel(() => new FakeResolver(), (_, _, _, _, token) =>
        {
            attempt = token;
            return pending.Task;
        });
        var w = new LoginWindow(model);
        w.Show();
        model.OperatorName = "alice";
        model.Password = "sample";
        var submit = w.FindControl<Button>("SubmitLogin")!;
        Render(w, "ready");
        var point = submit.TranslatePoint(new Point(12, 20), w)!.Value;
        for (int i = 0; i < 2; i++)
        {
            w.MouseMove(point);
            w.MouseDown(point, MouseButton.Left);
            w.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            w.UpdateLayout();
        }
        Assert.True(model.SigningIn);
        Assert.True(attempt.CanBeCanceled);
        Assert.False(attempt.IsCancellationRequested);
        Assert.Equal(point, submit.TranslatePoint(new Point(12, 20), w));
        Render(w, "waiting");
        pending.SetException(new ControlException("InvalidCredentials"));
        await model.LoginCommand.ExecutionTask!;
        Dispatcher.UIThread.RunJobs();
        Render(w, "denied");
        Assert.Equal(point, submit.TranslatePoint(new Point(12, 20), w));
        Assert.True(w.FindControl<TextBox>("PasswordBox")!.IsFocused);
        Assert.Empty(model.Password);
        w.Close();
    }

    [AvaloniaFact]
    public void PasswordRevealsOnlyWhileHeld()
    {
        var model = new LoginViewModel(() => new FakeResolver(), (_, _, _, _, _) => throw new InvalidOperationException());
        var w = new LoginWindow(model);
        w.Show();
        w.Activate();
        w.UpdateLayout();
        var box = w.FindControl<TextBox>("PasswordBox")!;
        model.Password = "sample";
        var eye = w.FindControl<Button>("Reveal")!;
        var p = eye.TranslatePoint(new Point(18, 18), w)!.Value;
        w.MouseMove(p);
        w.MouseDown(p, MouseButton.Left);
        Assert.True(box.RevealPassword);
        w.MouseUp(p, MouseButton.Left);
        Assert.False(box.RevealPassword);
        w.Close();
        Assert.Empty(model.Password);
    }

    [AvaloniaFact]
    public async Task EscapeCancelsMfaAndClearsCode()
    {
        var model = new LoginViewModel(() => new FakeResolver(), async (_, _, _, prompt, token) =>
        {
            await prompt(token);
            return new FakeSession();
        });
        var w = new LoginWindow(model) { Width = 480, Height = 580 };
        w.Show();
        Render(w, "login-small");
        model.OperatorName = "alice";
        model.Password = "sample";
        var pending = model.LoginCommand.ExecuteAsync(null);
        Assert.True(model.WaitingForMfa);
        model.Otp = "012";
        Press(w, PhysicalKey.Escape);
        await pending;
        Assert.False(model.WaitingForMfa);
        Assert.Empty(model.Otp);
        Assert.Empty(model.Password);
        Assert.Contains("zrušeno", model.Message);
        w.Close();
    }

    [Fact]
    public async Task LostReplyIsLookedUpWithoutRepeatingTheWrite()
    {
        var session = new FakeSession { LoseReply = true };
        var vm = new Workspace { Text = "Restart" };
        await vm.Attach(session);
        vm.AnnouncementGroup = vm.TargetGroups.First();
        await vm.PreviewCommand.ExecuteAsync(null);
        session.Online = false;
        await vm.Tick();
        Assert.False(vm.Ready);
        Assert.NotEmpty(vm.LastSeen);
        session.Online = true;
        session.Generation++;
        await vm.Tick();
        await vm.PreviewCommand.ExecuteAsync(null);
        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.True(vm.History.Single().Pending);
        session.Generation++;
        await vm.Tick();
        var saved = Assert.Single(vm.History);
        Assert.Equal("Sent", saved.Status);
        Assert.Equal("Odesláno", saved.Caption);
        Assert.Contains("Odesláno", saved.Detail);
        Assert.Equal(1, session.Writes);
        await vm.LogoutCommand.ExecuteAsync(null);
        Assert.Empty(vm.History);
    }
}
