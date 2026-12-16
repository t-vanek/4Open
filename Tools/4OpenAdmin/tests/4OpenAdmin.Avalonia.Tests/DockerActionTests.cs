using System.Collections.Immutable;
using Avalonia.Headless.XUnit;
using FourOpen.Admin.Client;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    private static ManagementSession DockerSession(params string[] rights)
    {
        var session = new ManagementSession { Permissions = ["services.read", "operations.read.own", ..rights] };
        var first = session.Frame!;
        session.Frame = first with { Services = first.Services.Values.Where(s => s.Id is 101 or 103)
            .Select(s => s with
            {
                Name = s.Id == 101 ? "TWORLD_GSP" : "TMAP_GSP", ControlMode = "Docker",
                HostLabel = s.Id == 101 ? "worldsvr" : "mapsvr", RestartEnabled = null, RestartPersisted = null
            }).ToImmutableDictionary(s => s.Id) };
        return session;
    }

    [AvaloniaTheory]
    [InlineData(860,650)]
    [InlineData(1200,800)]
    public async Task DockerActionsHaveAnExplicitTargetAndNeverChangeTheGroup(int width, int height)
    {
        var session = DockerSession("services.start","services.stop","services.reconnect","services.restart-policy.write","services.autostart.write");
        var vm = new Workspace { EnvironmentName = "4Open Docker", JournalRoot = Directory.CreateTempSubdirectory().FullName };
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = width, Height = height };
        window.Show();
        vm.Services.Selected = vm.Services.Rows.Single(row => row.Id == 101);
        Assert.True(vm.DockerRestart && vm.DockerStop && vm.CanReconnect);
        Assert.False(vm.CanAuto || vm.CanStart || vm.CanRestart);
        Render(window, $"docker-running-{width}");
        await vm.PreviewServiceCommand.ExecuteAsync("Restart");
        Assert.True(vm.Destructive && vm.Reviewing);
        Assert.Single(vm.ReviewRows);
        Assert.Contains("worldsvr", vm.ReviewSummary);
        Assert.Contains("Mapu", vm.ReviewWarning);
        Render(window, $"docker-review-{width}");
        vm.CancelServiceCommand.Execute(null);
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        Assert.True(vm.Reviewing);
        Assert.False(session.Reviewed!.WholeGroup);
        var frame = session.Frame!;
        var world = frame.Services[101];
        session.Frame = frame with { Services = frame.Services.SetItem(101, world with { StatusCode = 1, LinkState = "Disconnected" }) };
        await vm.Tick();
        Assert.False(vm.Reviewing || vm.DockerRestart || vm.DockerStop);
        Assert.True(vm.CanStart);
        Render(window, $"docker-stopped-{width}");
        await vm.PreviewServiceCommand.ExecuteAsync("Start");
        Assert.True(vm.Reviewing && !vm.Destructive);
        session.Online = false;
        await vm.Tick();
        Assert.False(vm.Reviewing || vm.CanStart || vm.DockerRestart || vm.DockerStop);
        Assert.Equal(0, session.Submissions);
        await vm.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task StopAloneCannotRestartAndStaleDockerDataCannotStop()
    {
        var session = DockerSession("services.stop");
        var vm = new Workspace();
        await vm.Attach(session);
        vm.Services.Selected = vm.Services.Rows.Single(s => s.Id == 103);
        Assert.True(vm.DockerStop);
        Assert.False(vm.DockerRestart);
        await vm.PreviewServiceCommand.ExecuteAsync("Restart");
        Assert.Null(session.Reviewed);
        var frame = session.Frame!;
        session.Frame = frame with { Services = frame.Services.SetItem(103, frame.Services[103] with { StatusCode = uint.MaxValue }) };
        await vm.Tick();
        Assert.False(vm.CanStart || vm.CanStop || vm.DockerRestart);
        Assert.Contains("nelze ověřit", vm.ActionNotice);
        await vm.Close();
    }
}
