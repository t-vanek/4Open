using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using FourOpen.Admin.Client;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [Fact]
    public void TerminalOptionsAreScopedAndBounded()
    {
        foreach (var invalid in new[] {
            "monitor --interval 0s", "monitor --interval 61s", "monitor --interval 5m", "monitor --sort desc",
            "monitor infrastructure --problems", "monitor --compact --compact", "monitor map 1 --problems",
            "monitor --history 2h", "monitor --history 0m", "monitor services --history 1h",
            "monitor --history 5m --compact", "monitor --history 5m --group 1",
            "issues --sort desc", "latency --critical", "connections --sort users",
            "restarts --failed --pending", "restarts --since 4d", "restarts --last 0", "restart --since 10m"
        }) Assert.Null(TerminalCommand.Parse(invalid, out _));

        var cmd = TerminalCommand.Parse("monitor --group \"New Realm\" --interval 5s --compact --problems", out _)!;
        Assert.Equal("New Realm", cmd.Group);
        Assert.Equal(TimeSpan.FromSeconds(5), cmd.Interval);
        Assert.True(cmd.Compact && cmd.Problems);
    }

    [AvaloniaFact]
    public async Task TerminalReportsSortValidValuesBeforeMissingData()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        var frame = session.Frame!;
        session.Frame = frame with { Samples = frame.Samples
            .SetItem(103, frame.Samples[103] with { PingMs = 199, Sessions = 0, Users = 4 })
            .SetItem(104, frame.Samples[104] with { PingMs = 0, Sessions = 502, Users = 99 })
            .Remove(513) };
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal("monitor maps --sort players --group Lapiris");
            Assert.StartsWith("map 02", vm.Output.MonitorLines.First(l => l.Text.StartsWith("map")).Text);
            await vm.ExecuteTerminal("clear");
            await vm.ExecuteTerminal("latency --sort desc");
            Assert.StartsWith("map 01", vm.Output.Events.First(e => e.Response).Message);
            Assert.StartsWith("login", vm.Output.Events.Last().Message);
            await vm.ExecuteTerminal("clear");
            await vm.ExecuteTerminal("connections --sort asc");
            Assert.StartsWith("map 01", vm.Output.Events.First(e => e.Response).Message);
            await vm.ExecuteTerminal("monitor --problems");
            Assert.DoesNotContain(vm.Output.MonitorLines, l => l.Text.StartsWith("map 01"));
            await vm.ExecuteTerminal("issues --critical");
            Assert.DoesNotContain("map 01", vm.Output.Events.Last().Message);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task TerminalIntervalDoesNotDelayLossOfFreshnessOrGroupAccess()
    {
        var vm = PanelWorkspace();
        var session = new DomainSession();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal("monitor --group Lapiris --interval 10s");
            var lines = vm.Output.MonitorLines;
            Assert.DoesNotContain(lines, l => l.Text.Contains("Jih"));
            Assert.Contains(lines, l => l.Text.Contains("Lapiris"));
            Assert.Equal(0, session.Measurements);
            session.Advance(1, 23);
            await vm.Tick();
            Assert.Same(lines, vm.Output.MonitorLines);
            session.Advance(9, 51);
            await vm.Tick();
            Assert.Contains(vm.Output.MonitorLines, l => l.Text.Contains(" 51 "));
            session.Online = false;
            await vm.Tick();
            Assert.Contains("Offline", Assert.Single(vm.Output.MonitorLines).Text);
            session.Online = true;
            await vm.Tick();
            Assert.Contains(vm.Output.MonitorLines, l => l.Text.Contains("Lapiris"));
            vm.Output.TogglePauseCommand.Execute(null);
            session.VisibleGroups = [0, 2];
            await vm.Tick();
            Assert.Empty(vm.Output.MonitorLines);
            Assert.DoesNotContain("Lapiris", vm.Output.Text);
            Assert.False(vm.Output.Paused);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task TerminalIntervalCannotOutliveDisplayedMeasurement()
    {
        var vm = PanelWorkspace();
        var session = new DomainSession();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal("monitor infrastructure --interval 60s");
            var first = vm.Output.MonitorLines;
            session.Advance(2);
            await vm.Tick();
            Assert.Same(first, vm.Output.MonitorLines);
            session.Advance(3);
            await vm.Tick();
            Assert.NotSame(first, vm.Output.MonitorLines);
            Assert.Contains(session.Frame!.ServerNow.ToLocalTime().ToString("HH:mm:ss"), vm.Output.MonitorLines[0].Text);
        }
        finally { await vm.Close(); }
    }

    [Fact]
    public void TerminalGraphKeepsEmptyBucketsAndExcludesInvalidValues()
    {
        var now = DateTimeOffset.UtcNow;
        (int Seconds, double? Value)[] samples = [(-61, 100), (-60, 0), (-30, null), (0, 8), (1, 9)];
        var line = TerminalCharts.Series("metric", samples, now, TimeSpan.FromMinutes(1),
            p => now.AddSeconds(p.Seconds), p => p.Value);
        Assert.Contains("avg 4", line.Text);
        Assert.Contains("max 8", line.Text);
        Assert.Equal("▁" + new string(' ', 30) + "█", line.Text.Split('│')[1]);
    }

    [AvaloniaFact]
    public async Task TerminalGraphsShowOnlySessionDataAndStopWhenAccessChanges()
    {
        var session = new DomainSession();
        var vm = PanelWorkspace();
        await vm.Attach(session);
        vm.StartHome();
        var window = new MainWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        void Capture(string name)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            Render(window, "console-monitor-" + name);
        }
        try
        {
            await vm.ExecuteTerminal("monitor infrastructure --history 1h");
            for (int i = 1; i <= 60; i++)
            {
                session.Advance(60, (uint)(80 + 60 * Math.Sin(i / 8d)));
                var f = session.Frame!;
                session.Frame = f with { Samples = f.Samples.SetItem(103, f.Samples[103] with { PingMs = (uint)(2 + i % 9) }) };
                await vm.Tick();
            }
            Assert.Contains(vm.Output.MonitorLines, l => l.Text.Contains("SYSTEM HISTORY"));
            Capture("system-history");
            await vm.ExecuteTerminal("monitor map 01 --history 1h");
            Assert.Contains(vm.Output.MonitorLines, l => l.Text.Contains("LAST 1h"));
            Assert.Contains(vm.Output.MonitorLines, l => l.Text.Contains("max 10 ms"));
            Capture("service-history");
            await vm.ExecuteTerminal("monitor --compact");
            Capture("compact");
            session.Permissions = ["services.read"];
            await vm.Tick();
            Assert.Empty(vm.Output.MonitorLines);
            Assert.DoesNotContain("cpu", vm.QuickHelpText);
            Assert.DoesNotContain("GiB", vm.Output.Text);
            session.Permissions = ["services.read", "agents.read"];
            session.Advance(1);
            await vm.Tick();
            await vm.ExecuteTerminal("monitor infrastructure --history 1h");
            Assert.Single(vm.Output.MonitorLines.Single(l => l.Text.StartsWith("CPU") && l.Text.Contains('│'))
                .Text.Split('│')[1].Trim());
        }
        finally { window.Close(); await vm.Close(); }
    }
}
