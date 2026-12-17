using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [AvaloniaTheory]
    [InlineData(860, 650)]
    [InlineData(1200, 800)]
    public async Task TerminalMonitorUpdatesInPlaceAndExitsToFeed(int width, int height)
    {
        var vm = PanelWorkspace();
        var session = new DomainSession();
        await vm.Attach(session);
        vm.StartHome();
        var window = new MainWindow(vm) { Width = width, Height = height };
        window.Show();
        var output = vm.Output;
        void Capture(string name)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            Render(window, $"console-monitor-{name}-{width}");
        }
        try
        {
            await vm.ExecuteTerminal("monitor");
            Assert.True(output.Monitoring);
            Assert.False(output.ShowIntro);
            Assert.Contains(output.MonitorLines, l => l.Text.Contains("Praha-01"));
            Assert.Contains(output.MonitorLines, l => l.Text.Contains("world 01"));
            Capture("all");
            var log = output.Text;
            var first = output.MonitorLines;
            Press(window, PhysicalKey.F8);
            session.Advance(1);
            await vm.Tick();
            Assert.Equal(1, session.Measurements);
            Assert.Same(first, output.MonitorLines);
            Press(window, PhysicalKey.F8);
            session.Advance(1);
            await vm.Tick();
            Assert.Equal(2, session.Measurements);
            Assert.NotSame(first, output.MonitorLines);
            Assert.Equal(log, output.Text);
            Press(window, PhysicalKey.Escape);
            Assert.False(output.Monitoring);
            Assert.Empty(output.MonitorLines);
            await vm.ExecuteTerminal("monitor map 1 --group Lapiris");
            Assert.Contains(output.MonitorLines, l => l.Text.Contains("Registration"));
            Assert.DoesNotContain(output.MonitorLines, l => l.Text.Contains("CPU"));
            Capture("detail");
            Assert.Contains(output.MonitorLines, l => l.Text.Contains("CONFIRMED"));
            session.Frame = session.Frame! with { ServerNow = session.Frame.ServerNow.AddSeconds(6) };
            await vm.Tick();
            Assert.Contains(output.MonitorLines, l => l.Text.Contains("Registration  UNKNOWN"));
            await vm.ExecuteTerminal("monitor maps --group 1");
            Assert.DoesNotContain(output.MonitorLines, l => l.Text.Contains("world 01"));
            Assert.Contains(output.MonitorLines, l => l.Text.Contains("map 01"));
            session.Online = false;
            await vm.Tick();
            Assert.Contains("waiting", Assert.Single(output.MonitorLines).Text);
            Capture("offline");
            await vm.ExecuteTerminal("services");
            Assert.False(output.Monitoring);
            Assert.Equal(2, session.Measurements);
        }
        finally { window.Close(); await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task TerminalMonitorDiscardsExpiredAndLateMeasurements()
    {
        var vm = PanelWorkspace();
        var session = new DomainSession();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal("monitor infrastructure");
            Assert.Contains(vm.Output.MonitorLines, l => l.Text.Contains("GiB"));
            session.Delayed = new();
            session.Advance(3);
            await vm.Tick();
            var token = session.LastToken;
            session.Advance(3);
            await vm.Tick();
            Assert.Equal(2, session.Measurements);
            Assert.DoesNotContain(vm.Output.MonitorLines, l => l.Text.Contains("GiB"));
            session.Permissions = ["services.read"];
            await vm.Tick();
            Assert.True(token.IsCancellationRequested);
            session.Delayed.SetResult(session.Reading());
            await vm.ExecuteTerminal("monitor");
            Assert.Contains(vm.Output.MonitorLines, l => l.Text.Contains("Infrastructure unavailable"));
            Assert.Contains(vm.Output.MonitorLines, l => l.Text.Contains("SERVICES"));
            Assert.Equal(2, session.Measurements);
            session.Permissions = [];
            await vm.Tick();
            Assert.Empty(vm.Output.MonitorLines);
            Assert.False(vm.Output.Monitoring);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task TerminalMonitorReportsUseScopedSamplesAndRespectMissingValues()
    {
        var vm = PanelWorkspace();
        var session = new DomainSession();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            var reading = session.Reading();
            session.Delayed = new();
            session.Delayed.SetResult(reading with { Sample = reading.Sample! with
                { CpuPercent = null, ReceiveBytesPerSecond = 0, SendBytesPerSecond = null } });
            await vm.ExecuteTerminal("overview");
            Assert.Contains("CPU        —", vm.Output.Text);
            Assert.Contains("RX 0 B/s    TX —", vm.Output.Text);
            Assert.Contains("SERVICES", vm.Output.Text);
            await vm.ExecuteTerminal("monitor world 01");
            Assert.Contains("Multiple matches", vm.Output.Events.Last().Message);
            Assert.False(vm.Output.Monitoring);
            await vm.ExecuteTerminal("monitor world 01 --group Lapiris");
            Assert.Contains("Lapiris", vm.Output.MonitorLines.First().Text);
            Assert.DoesNotContain(vm.Output.MonitorLines, l => l.Text.Contains("Jih"));
            foreach (var verb in new[] { "cpu", "disk", "network", "memory", "uptime", "infrastructure",
                "latency", "connections", "registrations", "issues", "dependencies world 01 --group Lapiris" })
            {
                await vm.ExecuteTerminal(verb);
                Assert.False(vm.Output.Events.Last().Error, verb);
            }
            Assert.Equal(7, session.Measurements);
            session.SupportsInfrastructure = false;
            await vm.ExecuteTerminal("cpu");
            Assert.Contains("Infrastructure unavailable", vm.Output.Text);
            Assert.Equal(7, session.Measurements);
            vm.Output.Input = "monitor wo";
            vm.CompleteTerminal();
            Assert.StartsWith("monitor world 01 --group ", vm.Output.Input);
            foreach (var line in new[] { "monitor agent", "monitor infrastructure --group 0", "memory 1", "issues --last 5", "cpu --group 1" })
                Assert.Null(TerminalCommand.Parse(line, out _));
        }
        finally { await vm.Close(); }
    }
}
