using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [AvaloniaFact]
    public async Task Review065ExpiredPreview()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal("restart map 02");
            Assert.NotNull(vm.TerminalCode);
            session.Frame = session.Frame! with { ServerNow = session.Reviewed!.ExpiresUtc.AddSeconds(1) };
            vm.RefreshQuickHelp();
            vm.Output.Input = "conf";
            vm.CompleteTerminal();
            var hint = vm.Output.Input;
            var help = vm.QuickHelpText;
            await vm.ExecuteTerminal("confirm " + vm.TerminalCode);
            Assert.Equal(0, session.Submissions);
            Assert.Equal("conf", hint);
            Assert.DoesNotContain("confirm", help);
            Assert.Contains("cancel", help);
            Assert.Contains("preview expired", vm.Output.Events.Last().Message);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task Review065CheckPatchWithoutAgent()
    {
        var vm = PanelWorkspace();
        var session = new NodeSession();
        session.Frame = session.Frame! with { Agent = session.Frame!.Agent! with { Link = AgentLink.Offline } };
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            vm.Output.Input = "check p";
            vm.CompleteTerminal();
            var hint = vm.Output.Input;
            var help = vm.QuickHelpText;
            await vm.ExecuteTerminal("check patch");
            Assert.Equal(0, session.Requests);
            Assert.Equal("check p", hint);
            Assert.DoesNotContain("check", help);
            Assert.Contains("live agent", await HelpOutput(vm, "help check"));
            session.Frame = session.Frame with { Agent = session.Frame.Agent! with { Link = AgentLink.Live } };
            vm.RefreshQuickHelp();
            Assert.Contains("check", vm.QuickHelpText);
            vm.Output.Input = "check p";
            vm.CompleteTerminal();
            Assert.Equal("check patch", vm.Output.Input);
            await vm.ExecuteTerminal(vm.Output.Input);
            Assert.Equal(1, session.Requests);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommandDecisionPatchMustRemainUniqueAndLiveAfterDiagnostics(bool duplicate)
    {
        var vm = PanelWorkspace();
        var session = new NodeSession { Slow = new() };
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            var task = vm.ExecuteTerminal("check patch");
            Assert.Equal(1, session.Loads);
            var frame = session.Frame!;
            session.Frame = duplicate
                ? frame with { Services = frame.Services.Add(1282, frame.Services[1281] with { Id = 1282, InstanceId = 2 }) }
                : frame with { Agent = frame.Agent! with { Link = AgentLink.Offline } };
            session.Slow.SetResult(session.Data);
            await task;
            Assert.Equal(0, session.Requests);
            Assert.Contains(duplicate ? "multiple Patch services" : "live agent", await HelpOutput(vm, "help check"));
            vm.Output.Input = "check p";
            vm.CompleteTerminal();
            Assert.Equal("check p", vm.Output.Input);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("log agent --le")]
    [InlineData("monitor --hi")]
    public async Task Review065OptionAccess(string input)
    {
        var vm = PanelWorkspace();
        var session = new DomainSession { Permissions = ["services.read"] };
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            vm.Output.Input = input;
            vm.CompleteTerminal();
            Assert.Equal(input, vm.Output.Input);
            await vm.ExecuteTerminal(input == "monitor --hi" ? "monitor --history 1h" : "log agent --level warn");
            Assert.False(vm.Output.Monitoring);
            Assert.Contains(input == "monitor --hi" ? "Infrastructure unavailable" : "permission required",
                vm.Output.Events.Last().Message);
            Assert.Equal(0, session.Measurements);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("restart")]
    [InlineData("monitor --bogus")]
    public async Task Review065Usage(string input)
    {
        var vm = PanelWorkspace();
        var session = new DomainSession { Permissions = ["services.read"] };
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal(input);
            var result = vm.Output.Events.Last().Message;
            Assert.DoesNotContain("infrastructure", result);
            Assert.DoesNotContain("restart <service>", result);
            Assert.Contains(input == "restart" ? "Unknown command" : "Usage: monitor", result);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task Review065GroupOption()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            vm.Output.Input = "restart map 2 --g";
            vm.CompleteTerminal();
            Assert.Equal("restart map 2 --group Lapiris", vm.Output.Input);
            await vm.ExecuteTerminal(vm.Output.Input);
            Assert.NotNull(vm.TerminalCode);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(860)]
    [InlineData(1200)]
    public async Task Review065ExplainPendingOperation(int width)
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        vm.StartHome();
        var window = new MainWindow(vm) { Width = width, Height = width == 860 ? 650 : 800 };
        window.Show();
        try
        {
            await vm.ExecuteTerminal("restart map 02");
            Assert.NotNull(vm.TerminalCode);
            await vm.ExecuteTerminal("confirm " + vm.TerminalCode);
            Assert.Equal(1, session.Submissions);
            Assert.True(Assert.Single(vm.History).Pending);
            var category = await HelpOutput(vm, "help --category control");
            var row = vm.Output.Events.Last(e => e.Message.Contains("Preview restarting")).Message;
            Assert.Contains("operation pending", row);
            Assert.Single(category.Split('\n'), line => line.Contains("operations --pending or verify"));
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            Render(window, $"console-decision-pending-{width}");
            foreach (var line in new[] { "help restart", "help --find restart", "restart map 02" })
            {
                var response = await HelpOutput(vm, line);
                Assert.Contains("operation pending", response);
                Assert.Contains("operations --pending or verify", response);
            }
            Assert.Null(vm.TerminalCode);
            Assert.Equal(1, session.Submissions);
        }
        finally { window.Close(); await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task CommandDecisionServiceHistoryDoesNotRequireAgentAccess()
    {
        var vm = PanelWorkspace();
        var session = new DomainSession { Permissions = ["services.read"] };
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            vm.Output.Input = "monitor map 1 --hi";
            vm.CompleteTerminal();
            Assert.Equal("monitor map 1 --history 1h", vm.Output.Input);
            await vm.ExecuteTerminal(vm.Output.Input);
            Assert.Contains(vm.Output.MonitorLines, line => line.Text.Contains("Latency"));
            Assert.Equal(0, session.Measurements);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task CommandDecisionGroupCompletionChecksTargetAccessAndQuotesNames()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        var frame = session.Frame!;
        session.AllowedServiceGroups = [1];
        session.Frame = frame with
        {
            Groups = frame.Groups.SetItem(1, "New Realm").SetItem(2, "Restricted"),
            Services = frame.Services.Add(204, frame.Services[104] with { Id = 204, GroupId = 2 }),
            AgentServices = frame.AgentServices.Add(204, frame.AgentServices[104] with { ServiceId = 204 })
        };
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            foreach (var input in new[] { "restart map 2 --g", "restart map 2 --group \"New R" })
            {
                vm.Output.Input = input;
                vm.CompleteTerminal();
                Assert.Equal("restart map 2 --group \"New Realm\"", vm.Output.Input);
            }
            vm.Output.Input = "restart map 2 --group R";
            vm.CompleteTerminal();
            Assert.Equal("restart map 2 --group R", vm.Output.Input);
            await vm.ExecuteTerminal("restart map 2 --group Restricted");
            Assert.Null(session.Reviewed);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task CommandDecisionGenerationChangeInvalidatesConfirmationBeforeTick()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal("restart map 02");
            var code = vm.TerminalCode;
            Assert.NotNull(code);
            session.Frame = session.Frame! with { Generation = ++session.Generation };
            vm.RefreshQuickHelp();
            Assert.DoesNotContain("confirm", vm.QuickHelpText);
            vm.Output.Input = "conf";
            vm.CompleteTerminal();
            Assert.Equal("conf", vm.Output.Input);
            await vm.ExecuteTerminal("confirm " + code);
            Assert.Equal(0, session.Submissions);
        }
        finally { await vm.Close(); }
    }
}
