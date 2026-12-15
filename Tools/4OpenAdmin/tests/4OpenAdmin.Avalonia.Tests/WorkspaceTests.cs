using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using FourOpen.Admin.Client;
using FourOpen.Admin.Client.Discovery;
using FourOpen.Control.Contracts.V2;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(FourOpen.Admin.Desktop.Tests.TestApp))]
namespace FourOpen.Admin.Desktop.Tests;

public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().WithInterFont().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public class WorkspaceTests
{
    private sealed class FakeResolver(bool multiple = false) : IControlServerResolver
    {
        public int Attempts { get; private set; }
        public string? DefaultProfile => multiple ? null : Profiles[0];
        public IReadOnlyList<string> Profiles { get; } = multiple ? ["Produkce", "Test"] : ["4Open • Produkce"];
        public Task<DiscoveryResult> DiscoverAsync(string? profile = null, CancellationToken cancellationToken = default)
        {
            Attempts++;
            return Task.FromResult(new DiscoveryResult(Profiles, profile == null ? null :
                new DiscoveredServer(profile, new Uri("https://control.example.org/"))));
        }
    }

    private sealed class FakeSession : IGameAdminSession
    {
        public long Generation { get; set; } = 1;
        public bool Online { get; set; } = true;
        public int Writes { get; private set; }
        public bool LoseReply { get; set; }
        public Task<SessionEnd> Completion { get; } = new TaskCompletionSource<SessionEnd>().Task;
        public IReadOnlyList<string> Permissions { get; init; } =
            ["items.search", "announcements.send", "announcements.send.all", "game.operations.read.own"];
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
        public ValueTask DisposeAsync() { Online = false; return ValueTask.CompletedTask; }
        public Task<ItemSearchResult> FindItemsAsync(FindItemsQuery q, CancellationToken token) =>
            Task.FromResult(new ItemSearchResult(q.GroupId, [new(101, "Found", [new(77, 1, "Café")])]));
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
        Assert.Equal(5, vm.Services.Length);
        Render(window, "services");
        vm.Page = 1;
        vm.Group = "1";
        vm.ItemId = "77";
        await vm.FindCommand.ExecuteAsync(null);
        Assert.Equal("Café", Assert.Single(vm.Matches).Name);
        Render(window, "items");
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
        await vm.PreviewCommand.ExecuteAsync(null);
        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal(1, session.Writes);
        Render(window, "operations");
        await vm.LogoutCommand.ExecuteAsync(null);
        Assert.Empty(vm.Services);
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
        var menu = window.FindControl<ListBox>("Navigation")!;
        var views = new[] { "ServicesView", "ItemsView", "AnnouncementView", "HistoryView" };
        for (var i = 0; i < views.Length; i++)
        {
            menu.SelectedIndex = i;
            window.UpdateLayout();
            Assert.Equal(i, vm.Page);
            foreach (var name in views)
                Assert.Equal(views[i] == name, window.FindControl<Grid>(name)!.IsEffectivelyVisible);
        }
        menu.SelectedIndex = 0;
        vm.Filter = "rELay";
        Assert.Equal("Relay 01", Assert.Single(vm.VisibleServices).Name);
        vm.Filter = "Jih";
        Assert.Equal(2, vm.VisibleServices.Length);
        vm.Filter = "99999";
        Assert.Empty(vm.VisibleServices);
        vm.Filter = "";
        Render(window, "services-small");
        menu.SelectedIndex = 2;
        vm.Group = "1";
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
        Assert.Equal(0, menu.SelectedIndex);
        Assert.False(window.FindControl<ListBoxItem>("ItemsPage")!.IsEffectivelyEnabled);
        Assert.False(window.FindControl<ListBoxItem>("AnnouncementPage")!.IsEffectivelyEnabled);
        Assert.False(window.FindControl<ListBoxItem>("HistoryPage")!.IsEffectivelyEnabled);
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
        var pending = new TaskCompletionSource<IGameAdminSession>();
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
        var vm = new Workspace { Group = "1", Text = "Restart" };
        await vm.Attach(session);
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
