using Avalonia.Headless.XUnit;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using System.Collections.Immutable;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [Fact]
    public void UncertainReservationNeedsReviewInsteadOfRetry()
    {
        Assert.Contains("uvolnit rezervaci", Workspace.ReasonText("ReviewRequired"));
        Assert.NotEqual(Workspace.ReasonText("Busy"), Workspace.ReasonText("ReviewRequired"));
        Assert.Contains("před provedením", Workspace.ReasonText("ReservationMismatch"));
    }

    [AvaloniaFact]
    public async Task HeldServiceShowsReviewOnOverviewAndStopsRetrying()
    {
        var session = new ManagementSession { Frame = HealthyFrame(), Rejection = "ReviewRequired" };
        var vm = new Workspace { JournalRoot = Directory.CreateTempSubdirectory().FullName, EnvironmentName = "4Open • Test" };
        await vm.Attach(session);
        vm.Services.Selected = vm.Services.Rows.First();
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        await vm.Tick();
        Assert.Equal(0, vm.Page);
        Assert.Equal(1, session.Submissions);
        Assert.Equal(0, session.Reads);
        Assert.Contains("uvolnit rezervaci", vm.OperationWarning!.Context);
        var window = new ModuleTestWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        Render(window, "reservation-review-860");
        window.Close();
    }

    [AvaloniaFact]
    public async Task RejectedInvalidPlanDoesNotScheduleAnotherReportRead()
    {
        var session = new ManagementSession { Frame = HealthyFrame(), InvalidPlan = true };
        var vm = new Workspace { JournalRoot = Directory.CreateTempSubdirectory().FullName };
        await vm.Attach(session);
        vm.Services.Selected = vm.Services.Rows.First();
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        await vm.Tick();
        session.Frame = session.Frame! with { ServerNow = session.Frame!.ServerNow.AddSeconds(5) };
        await vm.Tick();
        Assert.Equal(1, session.Submissions);
        Assert.Equal(1, session.Reads);
        Assert.Contains("před provedením", vm.OperationWarning!.Context);
    }

    private static MonitoringFrame GlobalFrame()
    {
        var f = DiagnosticFrame();
        Service Global(byte type, string name, string host) =>
            new((uint)(type * 256 + 1), 0, type, 1, 1, name, 4, "Connected")
            {
                ControlMode = "Docker", LinkGeneration = 3, HostLabel = host,
                Activity = type == 7 ? ServiceActivity.LogEvents : ServiceActivity.Connections
            };
        var services = new[] { Global(2, "TLOGIN_GSP", "loginsvr"), Global(5, "TPATCH_GSP", "patchsvr"),
            Global(7, "TLOG_GSP", "logsvr"), f.Services[101], f.Services[103] };
        return f with
        {
            Host = new("0.5.0", f.ServerNow.AddHours(-2)),
            Services = services.ToImmutableDictionary(s => s.Id),
            Samples = services.ToImmutableDictionary(s => s.Id, s => f.Samples[101] with
            {
                ServiceId = s.Id, Users = s.GroupId == 0 ? 0u : 104u, Sessions = s.TypeId == 2 ? 3u : 0u,
                Log = s.TypeId == 7 ? new(584, 2) : null
            }),
            Groups = f.Groups.SetItem(0, "Globální služby")
        };
    }

    [AvaloniaTheory]
    [InlineData(860,650)]
    [InlineData(1380,850)]
    public async Task GlobalServicesExposeActivityAndTargetedReview(int width, int height)
    {
        var session = DockerSession("services.start", "services.stop", "services.reconnect");
        session.Frame = GlobalFrame();
        var vm = new Workspace { EnvironmentName = "4Open Docker", JournalRoot = Directory.CreateTempSubdirectory().FullName };
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = width, Height = height };
        window.Show();
        var view = vm.Services;
        Assert.Equal(3, session.Frame.GlobalServices.Count());
        Assert.DoesNotContain(vm.TargetGroups, g => g.Id == 0);
        Assert.Contains("Orchestrator 0.5.0", view.Summary);
        Render(window, $"global-services-{width}");
        foreach (var (id, count, text) in new[] { (513u, "3", "přihlášení"), (1281u, "0", "Launcher"), (1793u, "584", "UDP") })
        {
            var row = view.Selected = view.Rows.Single(r => r.Id == id);
            Assert.Equal("Globální služby", row.Group);
            Assert.Equal("—", row.Players);
            Assert.Equal(count, row.ActivityValue);
            if (id == 1793)
            {
                Assert.Equal("2", row.SecondaryValue);
                Render(window, $"tlog-{width}");
            }
            Assert.True(vm.DockerRestart && vm.DockerStop);
            await vm.PreviewServiceCommand.ExecuteAsync("Restart");
            Assert.True(vm.Reviewing);
            Assert.Contains(text, vm.ReviewWarning);
            Assert.Equal(id == 1793 ? "—" : count, Assert.Single(vm.ReviewRows).Players);
            if (id == 513) Render(window, $"login-restart-{width}");
            vm.CancelServiceCommand.Execute(null);
        }
        session.Online = false;
        await vm.Tick();
        Assert.False(vm.DockerStop || vm.DockerRestart);
        Assert.Equal("—", view.Selected!.ActivityValue);
        Assert.Equal(0, session.Submissions);
        window.Close();
        await vm.Close();
    }

    [AvaloniaTheory]
    [InlineData(860,650)]
    [InlineData(1380,850)]
    public async Task PatchObservationSeparatesAgentFromGameLink(int width, int height)
    {
        var session = DockerSession("services.start", "services.stop", "services.reconnect");
        var f = GlobalFrame();
        var patch = f.Services[1281] with { ControlMode = "MonitorOnly", AgentObserved = true, HostLabel = "P01" };
        var agent = new AgentObservation(patch.Id, Guid.NewGuid(), "P01", AgentLink.Live, AgentProcess.Running, f.ServerNow);
        if (width > 860) patch = patch with { Binding = ServiceBinding.Observer(agent.NodeId) };
        session.Frame = f with { Services = f.Services.SetItem(patch.Id, patch), Agent = agent };
        var vm = new Workspace { EnvironmentName = "4Open Lab", JournalRoot = Directory.CreateTempSubdirectory().FullName };
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = width, Height = height };
        window.Show();
        var view = vm.Services;
        view.Query = "P01";
        var row = Assert.Single(view.Rows);
        view.Selected = row;
        Assert.Equal("Běží", row.Process);
        Assert.Contains("Agent připojen", row.AgentSummary);
        Assert.False(vm.CanStart || vm.CanStop || vm.CanReconnect || vm.DockerRestart);
        Render(window, $"patch-agent-{width}");
        session.Frame = session.Frame with { Samples = f.Samples.SetItem(patch.Id,
            f.Samples[patch.Id] with { ReceivedAt = f.ServerNow.AddSeconds(-72) }) };
        await vm.Tick();
        Assert.Equal(ServiceIssueCode.Timeout, row.Issue!.Problem.Code);
        Assert.Contains("P01", row.Issue.Next);
        Assert.DoesNotContain("obnovit spojení", row.Issue.Next);
        Render(window, $"patch-agent-timeout-{width}");
        session.Frame = session.Frame with { Samples = f.Samples };
        if (patch.Binding != null)
        {
            session.Frame = session.Frame with { Agent = agent with { NodeId = Guid.NewGuid() } };
            await vm.Tick();
            Assert.Equal("Neověřeno", row.Process);
            Assert.Equal(ServiceIssueCode.AgentUnavailable, row.Issue!.Problem.Code);
        }
        session.Frame = session.Frame with { Agent = agent with { Link = AgentLink.Offline, Process = AgentProcess.Unknown } };
        await vm.Tick();
        Assert.Equal("Neověřeno", row.Process);
        Assert.Equal(ServiceIssueCode.AgentUnavailable, row.Issue!.Problem.Code);
        Assert.Contains("Patch odpovídá", row.Issue.Title);
        Assert.Equal("0", row.ActivityValue);
        Render(window, $"patch-agent-offline-{width}");
        session.Frame = Disconnect(session.Frame, patch.Id);
        await vm.Tick();
        Assert.Contains("nelze ověřit", row.Issue!.Title);
        session.Frame = session.Frame with { Agent = agent };
        await vm.Tick();
        Assert.Equal("Běží", row.Process);
        Assert.Equal(ServiceIssueCode.Disconnected, row.Issue!.Problem.Code);
        Assert.Equal(0, session.Submissions);
        window.Close();
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task BindingRestrictionsOverrideLegacyModeAndOperatorPermissions()
    {
        var session = DockerSession("services.start", "services.stop", "services.reconnect");
        var frame = session.Frame!;
        var world = frame.Services[101];
        session.Frame = frame with { Services = frame.Services.SetItem(world.Id, world with
        {
            Binding = ServiceBinding.Docker with { Actions = ServiceActions.Stop }
        }) };
        var vm = new Workspace { EnvironmentName = "4Open Lab", JournalRoot = Directory.CreateTempSubdirectory().FullName };
        await vm.Attach(session);
        vm.Services.Selected = vm.Services.Rows.Single(row => row.Id == world.Id);
        Assert.True(vm.CanStop);
        Assert.False(vm.DockerRestart || vm.CanReconnect);
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        Assert.True(vm.Reviewing);
        session.Frame = frame with { Services = frame.Services.SetItem(world.Id, world with
        {
            Binding = ServiceBinding.Docker with { Actions = ServiceActions.None }
        }) };
        await vm.Tick();
        Assert.False(vm.CanStop);
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        Assert.Equal(0, session.Submissions);
        await vm.Close();
    }

    [Fact]
    public void ConnectedClientsInvalidateAnEmptyPatchPreview()
    {
        var f = GlobalFrame();
        var patch = f.Services[1281];
        var target = new ServiceActionTarget(patch.Id, patch.Name, 0, 4, false, false, true, true, 3,
            Guid.NewGuid(), Guid.NewGuid(), null, f.ServerNow)
            { Activity = ServiceActivity.Connections, Connections = 0 };
        var busy = f with { Samples = f.Samples.SetItem(patch.Id, f.Samples[patch.Id] with { Sessions = 1 }) };
        var latest = OperationImpactEvaluator.Latest(busy, target);
        Assert.Null(latest.Users);
        Assert.True(OperationImpact.RequiresNewPreview("Restart", OperationImpact.Count(target), OperationImpact.Count(latest)));
        Assert.Null(OperationImpactEvaluator.Latest(f with { Source = MonitoringSource.Offline }, latest).Connections);
    }
}
