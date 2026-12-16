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
    [InlineData(1200, 800)]
    [InlineData(860, 650)]
    public async Task OperationsConsoleFollowsCommandsAndKeepsTheFilterAcrossDetails(int width, int height)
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
            var box = window.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "LogText");
            Assert.True(box.IsReadOnly && box.AcceptsReturn && box.IsEffectivelyVisible);
            Assert.True(box.Bounds.Height > 340 && box.Bounds.Width > 580);
            var button = window.GetVisualDescendants().OfType<Button>().Single(b =>
                b.IsEffectivelyVisible && b.CommandParameter is ConsoleService s && s.Row.Id == 101);
            button.Command!.Execute(button.CommandParameter);
            Assert.Equal(101u, log.Selected!.Row.Id);
            Assert.DoesNotContain("Map 02", log.Text);
            ClickDomain(window, "ConsoleDetail");
            Assert.Equal(0, vm.Page);
            Assert.Equal(101u, vm.Services.Selected!.Id);
            ClickDomain(window, "ManageService");
            ClickDomain(window, "RestartContainer");
            ClickDomain(window, "ConfirmService");
            AdvanceProgress(session, ServiceReadiness.Pending, 16);
            await vm.Tick();
            Assert.True(vm.ProgressOpen);
            Press(window, PhysicalKey.F12);
            Assert.Equal(8, vm.Page);
            Assert.False(vm.ProgressOpen);
            Assert.Equal(101u, log.Selected!.Row.Id);
            Assert.Contains("Příkaz proveden", log.Text);
            Assert.Contains("chybí nová registrace", log.Text);
            ClickDomain(window, "PauseOutput");
            var snapshot = log.Text;
            AdvanceProgress(session, ServiceReadiness.Ready, 23);
            await vm.Tick();
            Assert.Equal(snapshot, log.Text);
            Assert.True(log.Paused);
            Assert.Contains("Nové řádky", log.PauseText);
            Render(window, $"console-paused-{width}");
            ClickDomain(window, "ResumeOutput");
            Assert.Contains("Všechny požadované kontroly prošly", log.Text);
            Assert.Single(log.Text.Split('\n'), x => x.Contains("Příkaz proveden"));
            Assert.Contains(session.Saved!.CompletedUtc!.Value.ToLocalTime().ToString("HH:mm:ss"), log.Text);
            ClickDomain(window, "ConsoleAll");
            Assert.Null(log.Selected);
            Render(window, $"console-events-{width}");
            log.ProblemsOnly = true;
            Assert.Contains("chybí nová registrace", log.Text);
            Assert.DoesNotContain("HOTOVO", log.Text);
            log.ProblemsOnly = false;
            log.Search = "Tlog";
            Assert.Contains("TLog", log.Text);
            Assert.DoesNotContain("World 01", log.Text);
            log.Search = "";
            ClickDomain(window, "ClearOutput");
            Assert.Empty(log.Text);
            Assert.Single(vm.History);
            Assert.Equal(1, session.Submissions);
            await vm.Tick();
            Assert.Empty(log.Text);
            vm.OpenModule(0);
            ClickDomain(window, "openConsole");
            Assert.Equal(8, vm.Page);
        }
        finally { window.Close(); await vm.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(1200, 800)]
    [InlineData(860, 650)]
    public async Task ConsoleControlPanelReviewsAndRunsWithoutOpeningDetails(int width, int height)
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
            vm.Output.FilterCommand.Execute(vm.Output.Services.Single(s => s.Row.Id == 101));
            Assert.Null(vm.Services.Selected);
            Assert.Equal(101u, vm.ActionTarget!.Id);
            Assert.False(vm.CanGoBack);
            Render(window, $"console-selected-{width}");
            var title = window.GetVisualDescendants().OfType<TextBlock>().Single(b => b.Name == "ConsoleTitle");
            Assert.Equal("Herní svět", title.Text);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Name == "ConsoleHistory" && b.IsEffectivelyVisible);
            ClickDomain(window, "ConsoleManage");
            Assert.True(vm.ManagingService);
            Assert.Equal(8, vm.Page);
            Assert.Contains("Lapiris", vm.PanelTarget);
            Assert.Contains("World 01", vm.PanelTarget);
            Render(window, $"console-manage-{width}");
            ClickDomain(window, "RestartContainer");
            Assert.True(vm.Reviewing);
            Assert.Equal(101u, session.Reviewed!.ServiceId);
            Assert.Equal(2, vm.OtherImpacts.Length);
            Render(window, $"console-review-{width}");
            Press(window, PhysicalKey.Escape);
            Assert.True(vm.ManagingService);
            Press(window, PhysicalKey.Escape);
            Assert.False(vm.PanelOpen);
            Assert.Equal(0, session.Submissions);
            ClickDomain(window, "ConsoleManage");
            ClickDomain(window, "RestartContainer");
            ClickDomain(window, "ConfirmService");
            Assert.False(vm.ProgressOpen || vm.PanelOpen);
            Assert.True(vm.ProgressPending);
            Assert.Contains("POKYN", vm.Output.Text);
            AdvanceProgress(session, ServiceReadiness.Pending, 16);
            await vm.Tick();
            Assert.Contains("chybí nová registrace", vm.Output.Text);
            Assert.Contains("Lapiris", vm.ProgressScope);
            Assert.Equal(8, vm.Page);
            Render(window, $"console-pending-{width}");
            ClickDomain(window, "ConsoleProgress");
            Assert.True(vm.ProgressOpen);
            Press(window, PhysicalKey.Escape);
            Assert.False(vm.ProgressOpen);
            ClickDomain(window, "ConsoleAll");
            Assert.Null(vm.ActionTarget);
            Assert.False(vm.HasServiceActions);
            AdvanceProgress(session, ServiceReadiness.Ready, 23);
            await vm.Tick();
            Assert.Contains("HOTOVO", vm.Output.Text);
            Assert.Contains("World 01", vm.ProgressTitle);
            Render(window, $"console-control-{width}");
            Assert.Equal("Provozní konzole", title.Text);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Name == "ConsoleManage" && b.IsEffectivelyVisible);
            Assert.False(vm.CanGoBack);
            ClickDomain(window, "ConsoleHistory");
            Assert.Equal(3, vm.Page);
            Assert.True(vm.ShowingServices);
            ClickDomain(window, "goBack");
            Assert.Equal(8, vm.Page);
            Assert.Equal(1, session.Submissions);
        }
        finally { window.Close(); await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task ConsoleControlPanelInvalidatesReviewWhenControlIsRevoked()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        vm.StartHome();
        var window = new MainWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        try
        {
            vm.Output.FilterCommand.Execute(vm.Output.Services.Single(s => s.Row.Id == 101));
            ClickDomain(window, "ConsoleManage");
            ClickDomain(window, "RestartContainer");
            Assert.True(vm.Reviewing);
            session.Permissions = ["services.read", "agents.read", "operations.read.own"];
            await vm.Tick();
            Assert.False(vm.PanelOpen || vm.HasServiceActions);
            Assert.Equal("Pouze čtení", vm.ServiceAccess);
            await vm.ConfirmServiceCommand.ExecuteAsync(null);
            vm.ManageServiceCommand.Execute(null);
            Assert.False(vm.PanelOpen);
            Assert.Equal(0, session.Submissions);
            Render(window, "console-readonly-860");
            ClickDomain(window, "ConsoleDetail");
            Assert.Equal(101u, vm.Services.Selected!.Id);
            Assert.False(vm.HasServiceActions);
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
        Assert.Equal(4, vm.Page);
        Assert.Empty(vm.Output.Services);
        Assert.Empty(vm.Output.Text);
        Assert.False(vm.Output.Paused);
        session.Permissions = ["services.read", "agents.read"];
        await vm.Tick();
        Assert.Contains("World 01", vm.Output.Text);
        session.Online = false;
        await vm.Tick();
        await vm.Tick();
        Assert.Single(vm.Output.Text.Split('\n'), s => s.Contains("Spojení přerušeno"));
        await vm.Close();
        Assert.Empty(vm.Output.Text);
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
