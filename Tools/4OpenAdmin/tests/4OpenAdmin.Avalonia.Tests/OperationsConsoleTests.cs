using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [AvaloniaTheory]
    [InlineData(860, 650)]
    [InlineData(1200, 800)]
    public async Task OperationsConsoleKeycapsPreserveInputAndReflectLiveStateDuringPause(int width, int height)
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        var window = new MainWindow(vm) { Width = width, Height = height };
        window.Show();
        try
        {
            var output = vm.Output;
            var input = window.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "CommandLine");
            var bar = window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "StatusBar");
            void Keys(params string[] expected)
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.InRange(bar.Bounds.Height, 31, 33);
                var keys = bar.GetVisualDescendants().OfType<Border>()
                    .Where(b => b.Classes.Contains("keycap") && b.IsEffectivelyVisible).ToArray();
                Assert.Equal(expected, keys.Select(k => Assert.IsType<TextBlock>(k.Child).Text));
                Assert.All(keys, k => Assert.InRange(k.Bounds.Height, 19, 21));
            }
            input.Text = "log world 01";
            var initial = output.Text;
            Keys("F8", "Ctrl", "F", "F1");
            Assert.Equal("● Connected", output.ConnectionLabel);
            Assert.Equal("Ready 6/6", output.ReadySummary);
            Assert.Empty(output.WarningSummary);
            ClickDomain(window, "HelpOutput");
            Keys("Esc");
            ClickDomain(window, "FooterClose");
            ClickDomain(window, "SearchOutput");
            Keys("Esc");
            ClickDomain(window, "MoreOutput");
            Assert.True(window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CopyOutput").IsFocused);
            Press(window, PhysicalKey.Escape);
            Press(window, PhysicalKey.Escape);
            Assert.Equal("log world 01", input.Text);
            Assert.Equal(initial, output.Text);

            window.KeyPressQwerty(PhysicalKey.F8, RawInputModifiers.None);
            window.KeyPressQwerty(PhysicalKey.F8, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.F8, RawInputModifiers.None);
            Assert.True(output.Paused);
            Keys("F8");
            session.Online = false;
            await vm.Tick();
            Assert.Equal(initial, output.Text);
            Assert.Equal("● Reconnecting", output.ConnectionLabel);
            Assert.Equal("Ready —", output.ReadySummary);
            Assert.Equal("Players —", output.PlayerSummary);
            Assert.StartsWith("Last data ", output.WarningSummary);
            Assert.Contains("new", output.ResumeLabel);
            Render(window, $"console-disconnected-paused-{width}");
            Press(window, PhysicalKey.F8);
            Assert.False(output.Paused);
            Assert.Contains("Connection lost", output.Text);
            Assert.Equal("log world 01", input.Text);
            session.Online = true;
            await vm.Tick();
            Keys("F8", "Ctrl", "F", "F1");

            input.Text = "restart world 01";
            Press(window, PhysicalKey.Enter);
            Keys("Esc");
            var code = Assert.IsType<string>(vm.TerminalCode);
            Press(window, PhysicalKey.F8);
            Assert.False(output.Paused);
            Press(window, PhysicalKey.F1);
            ClickDomain(window, "FooterClose");
            Assert.Equal(code, vm.TerminalCode);
            input.Text = "status";
            ClickDomain(window, "CancelPreview");
            Assert.Null(vm.TerminalCode);
            Assert.Equal("status", input.Text);
            Assert.Equal(0, session.Submissions);
            Keys("F8", "Ctrl", "F", "F1");
        }
        finally { window.Close(); await vm.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(1200, 800)]
    [InlineData(860, 650)]
    public async Task OperationsConsoleFollowsCommandsAndKeepsTheFilterDuringVerification(int width, int height)
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        session.VerificationPending = true;
        await vm.Attach(session);
        vm.StartHome();
        var window = new MainWindow(vm) { Width = width, Height = height };
        window.Show();
        try
        {
            var log = vm.Output;
            Assert.Equal(8, vm.Page);
            var baseline = log.Text;
            Assert.Contains("Lapiris / World 01", baseline);
            Assert.Contains("TLog", baseline);
            Assert.Contains("[", baseline);
            await vm.Tick();
            Assert.Equal(baseline, log.Text);
            Render(window, $"console-home-{width}");
            var box = window.GetVisualDescendants().OfType<ListBox>().Single(b => b.Name == "LogEvents");
            Assert.True(box.IsEffectivelyVisible && box.SelectionMode == SelectionMode.Multiple);
            Assert.Equal(log.Events.Count, box.ItemCount);
            Assert.True(box.Bounds.Height > 90 && box.Bounds.Width >= width - 48);
            Assert.Single(window.GetVisualDescendants().OfType<ConsoleView>(), c => c.IsEffectivelyVisible);
            Assert.Single(window.GetVisualDescendants().OfType<TextBox>(), b => b.Name == "CommandLine" && b.IsEffectivelyVisible);
            Assert.Equal(6, log.Events.Count(e => e.Snapshot && e.ServiceId != 0));
            Assert.Equal("6/6 ready", log.ServiceSummary);
            Assert.Equal("Players 328", log.PlayerSummary);
            Assert.Contains("└─", baseline);
            ClickDomain(window, "SearchOutput");
            ClickDomain(window, "WarningFilter");
            ClickDomain(window, "FooterClose");
            Assert.True(log.ProblemsOnly);
            Assert.Empty(log.Events);
            ClickDomain(window, "ConsoleAll");
            Assert.Equal(baseline, log.Text);
            log.ShowLog(log.Services.Single(s => s.Row.Id == 101), false);
            Assert.DoesNotContain("Map 02", log.Text);
            await vm.ExecuteTerminal("restart world 01");
            Assert.NotNull(vm.TerminalCode);
            await vm.ExecuteTerminal("confirm " + vm.TerminalCode);
            AdvanceProgress(session, ServiceReadiness.Pending, 16);
            await vm.Tick();
            Assert.Equal(8, vm.Page);
            Assert.False(vm.ProgressOpen);
            Assert.Equal(101u, log.LogService!.Row.Id);
            Assert.Contains("Execution completed", log.Text);
            Assert.Contains("New registration missing", log.Text);
            ClickDomain(window, "PauseOutput");
            var snapshot = log.Text;
            AdvanceProgress(session, ServiceReadiness.Ready, 23);
            await vm.Tick();
            Assert.Equal(snapshot, log.Text);
            Assert.True(log.Paused);
            Assert.Contains("New", log.PauseText);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Render(window, $"console-paused-{width}");
            ClickDomain(window, "ResumeOutput");
            Assert.Contains("All checks passed", log.Text);
            Assert.Single(log.Text.Split('\n'), x => x.Contains("Execution completed"));
            Assert.Contains(session.Saved!.CompletedUtc!.Value.ToLocalTime().ToString("HH:mm:ss"), log.Text);
            ClickDomain(window, "ConsoleAll");
            Assert.Null(log.LogService);
            Render(window, $"console-events-{width}");
            log.ProblemsOnly = true;
            Assert.Contains("New registration missing", log.Text);
            Assert.DoesNotContain("DONE", log.Text);
            log.ProblemsOnly = false;
            log.Search = "Tlog";
            Assert.Contains("TLog", log.Text);
            Assert.DoesNotContain("World 01", log.Text);
            log.Search = "";
            window.KeyPressQwerty(PhysicalKey.E, RawInputModifiers.Control | RawInputModifiers.Shift);
            window.KeyReleaseQwerty(PhysicalKey.E, RawInputModifiers.Control | RawInputModifiers.Shift);
            ClickDomain(window, "ClearOutput");
            Assert.NotEmpty(log.Text);
            ClickDomain(window, "ConfirmClear");
            Assert.Empty(log.Text);
            Assert.Single(vm.History);
            Assert.Equal(1, session.Submissions);
            await vm.Tick();
            Assert.Empty(log.Text);
            Assert.Equal(8, vm.Page);
        }
        finally { window.Close(); await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task OperationsConsoleInvalidatesReviewWhenControlIsRevoked()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        vm.StartHome();
        var window = new MainWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        try
        {
            await vm.ExecuteTerminal("restart world 01");
            var code = Assert.IsType<string>(vm.TerminalCode);
            Assert.True(vm.Reviewing);
            session.Permissions = ["services.read", "agents.read", "operations.read.own"];
            await vm.Tick();
            Assert.False(vm.PanelOpen || vm.HasServiceActions);
            Assert.Equal("Pouze čtení", vm.ServiceAccess);
            Assert.Null(vm.TerminalCode);
            await vm.ExecuteTerminal("confirm " + code);
            Assert.Equal(0, session.Submissions);
            Render(window, "console-readonly-860");
        }
        finally { window.Close(); await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task OperationsConsoleRestrictedSessionCanRecoverOrLogOut()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        var permissions = session.Permissions;
        session.Permissions = ["operations.read.own"];
        await vm.Attach(session);
        var window = new MainWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        try
        {
            var console = window.FindControl<ConsoleView>("ConsolePage")!;
            var restricted = window.FindControl<TextBlock>("Restricted")!;
            Render(window, "console-restricted-860");
            Assert.True(restricted.IsEffectivelyVisible);
            Assert.False(console.IsEffectivelyVisible);
            session.Permissions = permissions;
            await vm.Tick();
            Assert.True(console.IsEffectivelyVisible);
            Assert.False(restricted.IsEffectivelyVisible);
            await vm.ExecuteTerminal("restart world 01");
            Assert.NotNull(vm.TerminalCode);
            session.Permissions = ["operations.read.own"];
            await vm.Tick();
            Assert.Null(vm.TerminalCode);
            Assert.True(restricted.IsEffectivelyVisible);
            Assert.False(console.IsEffectivelyVisible);
            Assert.Empty(vm.Output.Text);
            Assert.Equal(0, session.Submissions);
            ClickDomain(window, "Logout");
            await vm.LogoutCommand.ExecutionTask!;
            Assert.False(vm.SignedIn);
        }
        finally { window.Close(); await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task OperationsConsoleClearsPausedDataOnRevocationAndLogout()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        vm.StartHome();
        vm.Output.TogglePauseCommand.Execute(null);
        session.Permissions = ["operations.read.own"];
        await vm.Tick();
        Assert.Equal(Workspace.TerminalPage, vm.Page);
        Assert.False(vm.TerminalAvailable);
        Assert.Empty(vm.Output.Services);
        Assert.Empty(vm.Output.Text);
        Assert.False(vm.Output.Paused);
        session.Permissions = ["services.read", "agents.read"];
        await vm.Tick();
        Assert.Contains("World 01", vm.Output.Text);
        session.Online = false;
        await vm.Tick();
        await vm.Tick();
        Assert.Single(vm.Output.Text.Split('\n'), s => s.Contains("Connection lost"));
        Assert.Equal("Players —", vm.Output.PlayerSummary);
        Assert.Equal("Services —", vm.Output.ServiceSummary);
        await vm.Close();
        Assert.Empty(vm.Output.Text);
    }

    [AvaloniaTheory]
    [InlineData(860, 650)]
    [InlineData(1200, 800)]
    public async Task OperationsConsoleLinksMapWarningsToWorldAndKeepsPausedExportStable(int width, int height)
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        session.VerificationPending = true;
        await vm.Attach(session);
        vm.StartHome();
        var window = new MainWindow(vm) { Width = width, Height = height };
        window.Show();
        try
        {
            var log = vm.Output;
            var world = log.Services.Single(s => s.Row.Id == 101);
            var map = log.Services.Single(s => s.Row.Id == 104);
            log.Search = "world 01";
            log.LogService = world;
            Assert.NotEmpty(log.Events);
            await vm.ExecuteTerminal("restart world 01");
            Assert.NotNull(vm.TerminalCode);
            await vm.ExecuteTerminal("confirm " + vm.TerminalCode);
            AdvanceProgress(session, ServiceReadiness.Pending, 16);
            await vm.Tick();
            var id = session.Saved!.Result.OperationId;
            var warning = Assert.Single(log.Events, e => e.MissingRegistration);
            Assert.Equal(104u, warning.ServiceId);
            Assert.Equal(101u, warning.TargetId);
            Assert.Equal(id, warning.OperationId);
            Assert.Equal(id, map.PendingRegistration);
            Assert.Contains(log.Events, e => e.Kind == "SUBMIT" && e.OperationId == id);
            log.LogService = map;
            log.ProblemsOnly = true;
            Assert.Equal(warning, Assert.Single(log.Events));
            var json = log.Export(true);
            Assert.Equal(warning, Assert.Single(System.Text.Json.JsonSerializer.Deserialize<ConsoleEvent[]>(json)!));
            Assert.Contains("Lapiris / Map 02", log.Export(false));
            Assert.Contains("World 01", log.Export(false));
            var list = window.GetVisualDescendants().OfType<ListBox>().Single(b => b.Name == "LogEvents");
            list.SelectedIndex = 0;
            Assert.True(log.Paused);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            Render(window, $"console-warning-{width}");
            AdvanceProgress(session, ServiceReadiness.Ready, 23);
            await vm.Tick();
            Assert.Equal(json, log.Export(true));
            Assert.Null(map.PendingRegistration);
            Assert.Contains("New 0", log.PauseText);
            Assert.Contains("Resolved 1", log.PauseText);
            ClickDomain(window, "OnlyOperation");
            Assert.Null(log.LogService);
            Assert.Equal(id.ToString(), log.Search);
            Assert.False(log.ProblemsOnly);
            Assert.Contains("New 2", log.PauseText);
            ClickDomain(window, "ResumeOutput");
            Assert.All(log.Events, e => Assert.Equal(id, e.OperationId));
            Assert.True(Assert.Single(log.Events, e => e.MissingRegistration).Resolved);
            Assert.Contains(log.Events, e => e.Kind == "RESTORED" && e.ServiceId == 104);
            Assert.Single(log.Events, e => e.Kind == "DONE");
            log.Search = "";
            log.LogService = map;
            log.ProblemsOnly = true;
            Assert.Contains("Resolved", Assert.Single(log.Events).Description);
            window.KeyPressQwerty(PhysicalKey.E, RawInputModifiers.Control | RawInputModifiers.Shift);
            window.KeyReleaseQwerty(PhysicalKey.E, RawInputModifiers.Control | RawInputModifiers.Shift);
            ClickDomain(window, "ClearOutput");
            Render(window, $"console-clear-{width}");
            Press(window, PhysicalKey.Escape);
            Assert.NotEmpty(log.Events);
            Assert.Equal(map, log.LogService);
            Assert.Single(vm.History);
        }
        finally { window.Close(); await vm.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(860, 650)]
    [InlineData(1200, 800)]
    public async Task OperationsConsoleTerminalAcceptsKeyboardCommandsAndVerifiesWithoutResubmitting(int width, int height)
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        session.VerificationPending = true;
        await vm.Attach(session);
        vm.StartHome();
        var window = new MainWindow(vm) { Width = width, Height = height };
        window.Show();
        try
        {
            var log = vm.Output;
            var input = window.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "CommandLine");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(input.IsFocused);
            input.Text = "stat";
            Press(window, PhysicalKey.Tab);
            Assert.Equal("status", input.Text);
            Press(window, PhysicalKey.Enter);
            Assert.Contains("└─", log.Text);
            Render(window, $"console-terminal-{width}");
            input.Text = "rozpracováno";
            Press(window, PhysicalKey.ArrowUp);
            Assert.Equal("status", input.Text);
            Press(window, PhysicalKey.ArrowDown);
            Assert.Equal("rozpracováno", input.Text);
            input.Text = "restart world 01";
            Press(window, PhysicalKey.Enter);
            Assert.True(vm.Reviewing && !vm.PanelOpen);
            Assert.Null(log.LogService);
            Assert.Contains("TLog", log.Text);
            Assert.Contains("confirm " + vm.TerminalCode, log.Text);
            Assert.True(log.Confirming);
            await vm.ConfirmServiceCommand.ExecuteAsync(null);
            Assert.Equal(0, session.Submissions);
            Render(window, $"console-preview-{width}");
            input.Text = "confirm " + vm.TerminalCode;
            Press(window, PhysicalKey.Enter);
            Assert.False(vm.Reviewing || vm.PanelOpen || vm.ProgressOpen);
            Assert.Equal(1, session.Submissions);
            Assert.Null(log.LogService);
            AdvanceProgress(session, ServiceReadiness.Pending, 16);
            await vm.Tick();
            var id = session.Saved!.Result.OperationId.ToString("N")[..8];
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            Render(window, $"console-running-{width}");
            Assert.False(log.Confirming);
            await vm.ExecuteTerminal("operations --pending --last 1");
            Assert.Contains("#" + id, log.Text);
            await vm.ExecuteTerminal("operations " + id);
            Assert.Contains("New registration missing", log.Text);
            await vm.ExecuteTerminal("log TLog");
            Assert.Equal("TLog", log.LogService!.Row.Name);
            Assert.DoesNotContain("World 01", log.Export(false));
            Assert.DoesNotContain("confirm", log.Export(false));
            await vm.ExecuteTerminal("log tlog --level warn");
            Assert.Equal("TLog", log.LogService?.Row.Name);
            Assert.True(log.ProblemsOnly);
            Assert.DoesNotContain("World 01", log.Text);
            input.Text = "verify " + id;
            Press(window, PhysicalKey.Enter);
            Assert.Contains("verify " + id, log.Text);
            AdvanceProgress(session, ServiceReadiness.Ready, 23);
            var reads = session.Reads;
            await vm.ExecuteTerminal("verify #" + id);
            Assert.Equal(reads + 1, session.Reads);
            Assert.Contains("Verification  READY", log.Text);
            Assert.Equal(1, session.Submissions);
            await vm.Tick();
            Assert.False(log.Confirming);
            window.KeyPressQwerty(PhysicalKey.L, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.L, RawInputModifiers.Control);
            Assert.Empty(log.Text);
            await vm.ExecuteTerminal("log");
            Assert.Contains("Execution completed", log.Text);
            Assert.Contains("restart world 01", log.Text);
            Press(window, PhysicalKey.F1);
            var help = window.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Name == "QuickHelp");
            Assert.True(help.IsEffectivelyVisible);
            Assert.Contains("Ctrl+F", help.Text);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            Render(window, $"console-help-{width}");
            window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.F, RawInputModifiers.Control);
            Assert.True(window.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "ConsoleSearch").IsFocused);
            Press(window, PhysicalKey.Escape);
            Assert.True(input.IsFocused);
            Assert.False(vm.PanelOpen);
        }
        finally { window.Close(); await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task OperationsConsoleRejectsImplicitTargetsExpiredAndRevokedTerminalPlans()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal("log map 02");
            await vm.ExecuteTerminal("restart");
            await vm.ExecuteTerminal("restart world 01 && test");
            Assert.Null(session.Reviewed);
            Assert.DoesNotContain("&& test", vm.Output.Text);
            await vm.ExecuteTerminal("restart world 01");
            Assert.Equal(101u, session.Reviewed!.ServiceId);
            await vm.ExecuteTerminal("confirm špatně");
            Assert.Null(vm.TerminalCode);
            await vm.ExecuteTerminal("restart world 01");
            var code = vm.TerminalCode;
            Assert.NotNull(code);
            await vm.ExecuteTerminal("cancel");
            await vm.ExecuteTerminal("confirm " + code);
            await vm.ExecuteTerminal("restart world 01");
            code = vm.TerminalCode;
            session.Frame = session.Frame! with { ServerNow = session.Reviewed!.ExpiresUtc.AddSeconds(1) };
            await vm.Tick();
            await vm.ExecuteTerminal("confirm " + code);
            Assert.Null(vm.TerminalCode);
            Assert.False(vm.PanelOpen);
            session.Permissions = ["services.read", "agents.read", "operations.read.own"];
            await vm.Tick();
            await vm.ExecuteTerminal("restart world 01");
            Assert.Null(vm.TerminalCode);
            Assert.Equal(0, session.Submissions);
            vm.Output.Input = "draft";
            session.Permissions = [];
            await vm.Tick();
            vm.Output.Recall(-1);
            Assert.Empty(vm.Output.Input);
            Assert.Empty(vm.Output.Text);
        }
        finally { await vm.Close(); }
    }

    [Fact]
    public void OperationsConsoleBoundsMemoryAndKeepsEachEventOnOneLine()
    {
        var log = new OperationsConsole();
        var frame = PanelSession().Frame!;
        log.Observe(frame, [], "test");
        log.TogglePauseCommand.Execute(null);
        for (var i = 0; i <= OperationsConsole.Capacity; i++)
            log.Report(new(Guid.NewGuid(), "Unverified", $"Událost {i}\ntext\r\nspoof", false), null, 0, frame.ServerNow);
        log.TogglePauseCommand.Execute(null);
        Assert.Equal(OperationsConsole.Capacity, log.Text.Split('\n').Length);
        Assert.DoesNotContain("Událost 0 ", log.Text);
        Assert.Contains("Událost 1500 ", log.Text);
    }
}
