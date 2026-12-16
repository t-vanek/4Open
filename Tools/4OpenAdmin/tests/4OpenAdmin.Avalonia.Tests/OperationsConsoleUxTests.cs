using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [AvaloniaFact]
    public async Task OperationsConsoleProbeResultExpiresOnlyAfterANewerAgentReading()
    {
        var vm = PanelWorkspace();
        var session = new NodeSession();
        await vm.Attach(session);
        vm.StartHome();
        var window = new MainWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        try
        {
            await vm.ExecuteTerminal("health agent");
            await vm.ExecuteTerminal("check patch");
            var frame = session.Frame!;
            var stopped = session.Data.History[0] with { Status = "Observed", Observation = "Stopped", FinishedUtc = frame.ServerNow };
            session.Data = session.Data with { Pending = false, History = [stopped] };
            await vm.Agents.RefreshCommand.ExecuteAsync(null);
            await vm.Tick();
            var patch = vm.Output.Services.Single(s => s.Row.IsPatch);
            Assert.Equal("STOPPED", patch.Status);
            await vm.ExecuteTerminal("operations --failed");
            Assert.Contains("check patch", vm.Output.Events.Last().Message);
            Assert.Contains("STOPPED", vm.Output.Events.Last().Message);
            Assert.Contains(vm.Output.Events, e => e.Kind == "PROBE_STOPPED" && e.Label == "[WARN]");
            await vm.ExecuteTerminal("health patch");
            Assert.Contains("Connection    UNKNOWN", vm.Output.Text);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            Render(window, "console-probe-860");
            var now = frame.ServerNow.AddSeconds(1);
            session.Frame = frame with { ServerNow = now, Agent = frame.Agent! with { LastReportUtc = now } };
            await vm.Tick();
            Assert.Null(patch.StoppedAt);
        }
        finally { window.Close(); await vm.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(860, 650)]
    [InlineData(1200, 800)]
    public async Task OperationsConsoleRetainsDegradedRegistrationUntilNewWorldEvidence(int width, int height)
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        session.VerificationPending = true;
        var initial = session.Frame!;
        session.Frame = initial with { Samples = initial.Samples.SetItem(101, initial.Samples[101] with
            { RegisteredMaps = [new(1, 183, 41), new(2, 145, 41)] }) };
        await vm.Attach(session);
        vm.StartHome();
        var window = new MainWindow(vm) { Width = width, Height = height };
        window.Show();
        try
        {
            var log = vm.Output;
            var input = window.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "CommandLine");
            void Run(string line)
            {
                input.Text = line;
                Press(window, PhysicalKey.Enter);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            }
            void Capture(string name)
            {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
                Render(window, $"console-{name}-{width}");
            }
            Run("clear");
            Run("status");
            Run("services");
            Run("players");
            Run("health");
            Assert.Contains("[OK] All 6 services are healthy.", log.Text);
            Capture("overview");
            Run("restart world 1");
            Assert.NotEmpty(log.Countdown);
            Run("confirm " + vm.TerminalCode);
            Assert.Empty(log.Countdown);
            AdvanceProgress(session, ServiceReadiness.Pending, 16);
            await vm.Tick();
            var map = log.Services.Single(s => s.Target.Id == 104);
            Assert.Equal("PENDING", map.Status);
            AdvanceProgress(session, ServiceReadiness.Degraded, 63);
            Run("verify");
            await vm.Tick();
            Run("operations --failed");
            Assert.Contains("DEGRADED", log.Events.Last().Message);
            Assert.Equal(1, session.Submissions);
            Assert.Contains("Execution     COMPLETED", log.Text);
            Assert.Contains("Verification  DEGRADED", log.Text);
            Assert.Single(log.Events, e => e.MissingRegistration);
            Assert.Single(log.Events, e => e.Message == "Process state confirmed");
            Capture("verification");
            Run("clear");
            Run("health map 2");
            Run("status world 01");
            Run("status");
            Run("services");
            Assert.Contains("Registration  MISSING", log.Text);
            Assert.Equal("DEGRADED", map.Status);
            Assert.Equal("DEGRADED", log.Services.Single(s => s.Target.Id == 101).Status);
            Assert.True(log.HasWarnings);
            Assert.Equal("4/6 ready", log.ServiceSummary);
            Capture("degraded");

            var frame = session.Frame!;
            var sample = frame.Samples[101] with { RegisteredMaps = [new(1, 183, 41), new(2, 145, 42)] };
            session.Frame = frame with { Samples = frame.Samples.SetItem(101, sample) };
            await vm.Tick();
            Assert.True(map.Missing);
            var later = frame.ServerNow.AddSeconds(1);
            session.Frame = frame with { ServerNow = later, Samples = frame.Samples.SetItem(101, sample with
                { ReceivedAt = later, RegisteredMaps = [new(1, 183, 41), new(2, 145, 41)] }) };
            await vm.Tick();
            Assert.True(map.Missing);
            later = later.AddSeconds(1);
            session.Frame = frame with { ServerNow = later, Samples = frame.Samples.SetItem(101, sample with { ReceivedAt = later }) };
            await vm.Tick();
            Assert.False(map.Missing);
            Assert.Equal("READY", map.Status);
            Assert.Equal("6/6 ready", log.ServiceSummary);
            Run("log");
            Assert.True(Assert.Single(log.Events, e => e.MissingRegistration).Resolved);
        }
        finally { window.Close(); await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task OperationsConsoleCorrectionsCyclingAndReverseSearchPreserveTheDraft()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        vm.StartHome();
        var window = new MainWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var input = window.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "CommandLine");
            void Modified(PhysicalKey key, RawInputModifiers mods)
            {
                window.KeyPressQwerty(key, mods);
                window.KeyReleaseQwerty(key, mods);
            }
            input.Text = "restart world";
            Press(window, PhysicalKey.Enter);
            Assert.Equal("restart world", input.Text);
            Press(window, PhysicalKey.Tab);
            Assert.Equal("restart world 01", input.Text);
            Press(window, PhysicalKey.Enter);
            input.Text = "confirm xyz";
            Press(window, PhysicalKey.Enter);
            Assert.Null(vm.TerminalCode);
            Assert.Empty(vm.Output.Countdown);
            Assert.Equal(0, session.Submissions);
            Assert.Contains("[CANCEL] Preview cancelled. No action sent.", vm.Output.Text);
            Assert.Contains("Run restart world 01", vm.Output.Text);
            Render(window, "console-invalid-860");
            input.Text = "status map ";
            Press(window, PhysicalKey.Tab);
            Assert.Equal("status map 01", input.Text);
            Press(window, PhysicalKey.Tab);
            Assert.Equal("status map 02", input.Text);
            Modified(PhysicalKey.Tab, RawInputModifiers.Shift);
            Assert.Equal("status map 01", input.Text);
            Press(window, PhysicalKey.Enter);
            input.Text = "health map 2";
            Press(window, PhysicalKey.Enter);
            input.Text = "map";
            Modified(PhysicalKey.R, RawInputModifiers.Control);
            Assert.Equal("health map 2", input.Text);
            Modified(PhysicalKey.R, RawInputModifiers.Control);
            Assert.Equal("status map 01", input.Text);
            Press(window, PhysicalKey.Escape);
            Assert.Equal("map", input.Text);
            await vm.ExecuteTerminal("clear");
            await vm.ExecuteTerminal("log world 01");
            Assert.Contains(vm.Output.Events, e => e.ServiceId == 101);
            await vm.ExecuteTerminal("log map 2 --level error --last 20");
            Assert.Contains("No matching events", vm.Output.Text);
            Assert.Contains("Reset with log", vm.Output.Text);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Render(window, "console-empty-860");
        }
        finally { window.Close(); await vm.Close(); }
    }
}
