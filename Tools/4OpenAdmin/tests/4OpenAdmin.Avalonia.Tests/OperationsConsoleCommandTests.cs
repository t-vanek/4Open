using Avalonia.Headless.XUnit;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [Fact]
    public void OperationsConsoleGrammarIsEnglishAndRejectsPartialOrAmbiguousInput()
    {
        Assert.Equal("cancel check clear confirm connections cpu dependencies disk health help history infrastructure issues latency log memory monitor network operations overview players registrations restart restarts services start status stop uptime verify",
            string.Join(' ', TerminalCommand.Commands.Keys.Order(StringComparer.Ordinal)));
        foreach (var line in new[] { "stav", "hráči", "hraci", "pomoc", "historie", "potvrdit 12345678", "overit",
            "správa", "zrušit", "cls", "?", "agent start", "check agent", "check map 01", "restart", "start agent",
            "stop orchestrator", "restart world 01 --force", "status agent --group foo", "log --last -1", "log --last 0",
            "log --level info", "log --since 1d", "log --since 0m", "log --find \"a b", "log --find \"a\"b", "log --find \"\"",
            "log --last 5 --LAST 6", "operations --pending --failed", "operations --pending --pending", "help stav",
            "confirm", "cancel now", "start map 1\nrestart patch", "log " + new string('x', 160) })
            Assert.True(TerminalCommand.Parse(line, out _) == null, line);
        var cmd = TerminalCommand.Parse("LOG Map 2 --FIND \"server start\" --since 1H --group \"New Realm\" --last 50 --level WARN", out _)!;
        Assert.Equal("New Realm", cmd.Group);
        Assert.Equal("server start", cmd.Find);
        Assert.Equal(TimeSpan.FromHours(1), cmd.Since);
        Assert.Equal(50, cmd.Last);
        Assert.Equal("warn", cmd.Level);
    }

    [AvaloniaFact]
    public async Task OperationsConsoleProvidesStatusHealthHelpAndScopedCompletion()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            var output = vm.Output;
            await vm.ExecuteTerminal("STATUS");
            Assert.Contains("ORCHESTRATOR", output.Text);
            Assert.Contains("AGENT         Praha-01", output.Text);
            await vm.ExecuteTerminal("services");
            Assert.Contains("map 02", output.Text);
            await vm.ExecuteTerminal("players");
            Assert.Contains("ONLINE       328", output.Text);
            await vm.ExecuteTerminal("clear");
            await vm.ExecuteTerminal("health map 2 --group LAPIRIS");
            Assert.Contains("map 02", output.Text);
            Assert.DoesNotContain("map 01", output.Text);
            await vm.ExecuteTerminal("health orchestrator");
            Assert.Contains("Last cycle", output.Text);
            await vm.ExecuteTerminal("status agent");
            Assert.Contains("CONNECTED", output.Events.Last().Message);
            await vm.ExecuteTerminal("health agent");
            Assert.Contains("Last report", output.Text);
            foreach (var name in new[] { "patch", "login", "tlog" })
            {
                await vm.ExecuteTerminal("status " + name);
                Assert.Contains(name, output.Events.Last().Message);
            }
            await vm.ExecuteTerminal("help log");
            Assert.Contains("--since", output.Text);
            await vm.ExecuteTerminal("clear");
            await vm.ExecuteTerminal("stav");
            await vm.ExecuteTerminal("history");
            Assert.DoesNotContain("stav", output.Text);
            Assert.Contains("help log", output.Text);
            output.Input = "log map 02 --level e";
            vm.CompleteTerminal();
            Assert.Equal("log map 02 --level error", output.Input);
            output.Input = "restart wo";
            vm.CompleteTerminal();
            Assert.Equal("restart world 01", output.Input);
            session.Permissions = ["services.read"];
            await vm.Tick();
            output.Input = "restart wo";
            vm.CompleteTerminal();
            Assert.Contains("No match", output.Completion);
            await vm.ExecuteTerminal("status agent");
            Assert.Contains("permission", output.Text);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task OperationsConsoleDoesNotChooseBetweenGroupsOrCollidingOperationIds()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        var frame = session.Frame!;
        var other = frame.Services[104] with { Id = 204, GroupId = 2 };
        session.Frame = frame with
        {
            Services = frame.Services.Add(other.Id, other),
            Groups = frame.Groups.SetItem(2, "Second Realm"),
            AgentServices = frame.AgentServices.Add(other.Id, frame.AgentServices[104] with { ServiceId = other.Id })
        };
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal("restart map 02");
            Assert.Null(session.Reviewed);
            Assert.Contains("--group", vm.Output.Text);
            await vm.ExecuteTerminal("status map 2 --group \"Second Realm\"");
            Assert.Contains(vm.Output.Events, e => e.Response && e.Message.Contains("Second Realm"));
            await vm.ExecuteTerminal("restart map 2 --group lapiris");
            Assert.Equal(104u, session.Reviewed?.ServiceId);
            await vm.ExecuteTerminal("cancel");
            var first = Guid.Parse("12345678-1000-4321-8123-123456789012");
            var second = Guid.Parse("12345678-2000-4321-8123-123456789012");
            vm.History.Add(new(first, "Applied", "success", false, true));
            vm.History.Add(new(second, "Failed", "failure", false, true));
            await vm.ExecuteTerminal("operations --failed --last 1");
            Assert.Contains(second.ToString(), vm.Output.Events.Last().Message);
            Assert.DoesNotContain("success", vm.Output.Text);
            await vm.ExecuteTerminal("verify 12345678");
            Assert.Contains("ambiguous", vm.Output.Events.Last().Message);
            Assert.Equal(0, session.Reads);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task OperationsConsolePatchChecksAreInvalidatedDuringPreflight()
    {
        var vm = PanelWorkspace();
        var session = new NodeSession { Slow = new() };
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            var task = vm.ExecuteTerminal("check patch");
            Assert.Equal(1, session.Loads);
            session.Permissions = ["services.read"];
            await vm.Tick();
            session.Slow.SetResult(session.Data);
            await task;
            Assert.Equal(0, session.Requests);
            Assert.DoesNotContain("check patch", vm.Output.Text);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("Start")]
    [InlineData("Stop")]
    public async Task OperationsConsoleStartAndStopRequireFreshConfirmation(string action)
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        if (action == "Start")
        {
            var frame = session.Frame!;
            session.Frame = frame with
            {
                Services = frame.Services.SetItem(104, frame.Services[104] with { StatusCode = 1, LinkState = "Disconnected" }),
                AgentServices = frame.AgentServices.SetItem(104, frame.AgentServices[104] with { Process = AgentProcess.Stopped })
            };
        }
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal(action + " map 2 --group other");
            Assert.Null(session.Reviewed);
            await vm.ExecuteTerminal(action + " map 2 --group Lapiris");
            Assert.Equal(action, session.Reviewed?.Action);
            Assert.Equal(104u, session.Reviewed!.ServiceId);
            var code = vm.TerminalCode;
            Assert.NotNull(code);
            await vm.ExecuteTerminal("help confirm");
            Assert.Equal(code, vm.TerminalCode);
            Assert.Equal(0, session.Submissions);
            await vm.ExecuteTerminal("confirm " + code);
            await vm.ExecuteTerminal("confirm " + code);
            Assert.Equal(1, session.Submissions);
            await vm.ExecuteTerminal("clear");
            await vm.ExecuteTerminal("history");
            Assert.DoesNotContain(code, vm.Output.Text);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OperationsConsolePatchProbeTracksOnlyTheSubmittedRequest(bool lost)
    {
        var vm = PanelWorkspace();
        var session = new NodeSession { LoseReply = lost };
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal("check patch");
            Assert.Equal(1, session.Requests);
            await vm.ExecuteTerminal("check patch");
            Assert.Equal(1, session.Requests);
            var result = session.Data.History[0] with { Status = "Observed", Observation = "Running", FinishedUtc = session.Frame!.ServerNow };
            session.Data = session.Data with { Pending = false, History = [result] };
            await vm.Agents.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(session.Submitted, session.LookedUp);
            Assert.Contains("Process running", vm.Output.Text);
            var id = session.Submitted!.Value;
            Assert.Contains(vm.Output.Events, e => e.OperationId == id && e.Kind == "PROBE_OK" && e.Operation.Contains(id.ToString("N")[..8]));
            await vm.ExecuteTerminal("operations");
            Assert.Contains("check patch", vm.Output.Events.Last().Message);
            await vm.ExecuteTerminal("verify " + id.ToString("N")[..8]);
            Assert.Contains("Process running", vm.Output.Events.Last().Message);
            Assert.Equal(1, session.Requests);
            session.Permissions = ["services.read", "agents.read"];
            await vm.ExecuteTerminal("check patch");
            Assert.Equal(1, session.Requests);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task OperationsConsoleLogFiltersRollAndRestoreWithoutLosingReplies()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            var log = vm.Output;
            var now = session.Frame!.ServerNow;
            void Event(string detail, string status = "Failed", uint id = 104, int minutes = 0) =>
                log.Report(new(Guid.NewGuid(), status, detail, false), null, id, now.AddMinutes(minutes));
            Event("first match", minutes: -15);
            Event("second match");
            Event("ignore");
            Event("third match");
            Event("fourth match", "Unverified");
            Event("fifth match", id: 101);
            await vm.ExecuteTerminal("log map 2 --level error --since 10m --find match --last 2");
            Assert.Equal(new[] { "second match", "third match" }, log.Events.Where(e => e.Log).Select(e => e.Message));
            await vm.ExecuteTerminal("help verify");
            Event("sixth match");
            Assert.Equal(new[] { "third match", "sixth match" }, log.Events.Where(e => e.Log).Select(e => e.Message));
            Assert.Contains("verify [id]", log.Text);
            await vm.ExecuteTerminal("log agent");
            Assert.All(log.Events.Where(e => e.Log), e => Assert.Equal("AGENT", e.Kind));
            await vm.ExecuteTerminal("log orchestrator");
            Assert.All(log.Events.Where(e => e.Log), e => Assert.Equal("CONNECTION", e.Kind));
            await vm.ExecuteTerminal("clear");
            Assert.Empty(log.Text);
            await vm.ExecuteTerminal("log");
            Assert.Contains("first match", log.Text);
            Assert.False(log.HasFilter);
        }
        finally { await vm.Close(); }
    }
}
