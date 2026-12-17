using Avalonia.Headless.XUnit;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReviewRestartIsVisibleBeforeDetailedReport(bool reject)
    {
        var original = PanelSession();
        var session = new ManagementSession { Frame = original.Frame, Permissions = original.Permissions, ControlTarget = original.ControlTarget, Rejection = reject ? "PlanExpired" : null };
        var vm = PanelWorkspace();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal("restart map 02");
            Assert.NotNull(vm.TerminalCode);
            await vm.ExecuteTerminal("confirm " + vm.TerminalCode);
            Assert.Equal(1, session.Submissions);
            if (reject) Assert.Equal("Rejected", Assert.Single(vm.History).Status);
            await vm.ExecuteTerminal("restarts");
            Assert.Contains("restart map 02", vm.Output.Events.Last().Message);
            Assert.Contains(reject ? "REJECTED" : "PENDING", vm.Output.Events.Last().Message);
            await vm.ExecuteTerminal(reject ? "restarts --failed --last 1" : "restarts --pending --since 1h");
            Assert.Contains("restart map 02", vm.Output.Events.Last().Message);
            session.Frame = session.Frame! with { ServerNow = session.Frame.ServerNow.AddHours(2) };
            await vm.ExecuteTerminal("restarts --since 1h");
            Assert.Contains("No matching", vm.Output.Events.Last().Message);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task ReviewRegistrationAgreesWithHealth()
    {
        var session = new DomainSession();
        var vm = PanelWorkspace();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            session.Frame = session.Frame! with { ServerNow = session.Frame.ServerNow.AddSeconds(6) };
            await vm.Tick();
            await vm.ExecuteTerminal("registrations");
            Assert.Contains("UNKNOWN", vm.Output.Events.Last().Message);
            await vm.ExecuteTerminal("clear");
            await vm.ExecuteTerminal("health map 01");
            Assert.Contains("Registration  UNKNOWN", vm.Output.Text);
            await vm.ExecuteTerminal("status map 01");
            Assert.Contains("UNKNOWN", vm.Output.Events.Last().Message);
            await vm.ExecuteTerminal("monitor map 01");
            Assert.Contains(vm.Output.MonitorLines, line => line.Text.Contains("Registration  UNKNOWN"));
        }
        finally { await vm.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("issues")]
    [InlineData("latency")]
    [InlineData("connections")]
    [InlineData("registrations")]
    [InlineData("dependencies")]
    public async Task ReviewDisconnectedBeforeTick(string verb)
    {
        var session = new DomainSession();
        var vm = PanelWorkspace();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            session.Online = false;
            await vm.ExecuteTerminal(verb);
            var result = vm.Output.Events.Last();
            Assert.True(result.Warning);
            Assert.Contains("Offline", result.Message);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task ReviewScopeWhenUserLosesGroupDuringOverview()
    {
        var session = new DomainSession { Delayed = new() };
        var vm = PanelWorkspace();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal("clear");
            var pending = vm.ExecuteTerminal("overview");
            session.VisibleGroups = [0, 1];
            var prior = session.Frame!;
            session.Frame = prior with
            {
                Groups = prior.Groups.Remove(2),
                Services = prior.Services.Remove(201),
                Samples = prior.Samples.Remove(201)
            };
            session.Delayed.SetResult(session.Reading());
            await pending;
            Assert.DoesNotContain("Jih", vm.Output.Text);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task ReviewTabOnlyOffersPermittedCommands()
    {
        var session = new DomainSession();
        var vm = PanelWorkspace();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal("restarts");
            Assert.True(vm.Output.Events.Last().Error);
            vm.Output.Input = "restar";
            vm.CompleteTerminal();
            Assert.NotEqual("restarts", vm.Output.Input);
            await vm.ExecuteTerminal("help");
            Assert.DoesNotContain("restarts", vm.QuickHelpText);
            vm.Output.Input = "help restar";
            vm.CompleteTerminal();
            Assert.Contains("No match", vm.Output.Completion);
        }
        finally { await vm.Close(); }
    }
}
