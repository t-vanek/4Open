using Avalonia.Controls;
using FourOpen.Admin.Client;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [AvaloniaFact]
    public async Task RemoteActionsRequireFreshIdentityReviewAndAnExplicitGrant()
    {
        var node = new AgentTarget("lab", Guid.NewGuid(), 1281);
        var session = new ManagementSession { ControlTarget = node };
        var frame = session.Frame!;
        var binding = ServiceBinding.Remote(node.NodeId, Guid.NewGuid(), Guid.NewGuid());
        var service = frame.Services[101] with
        {
            TypeId = (byte)InstanceServiceKind.World, AgentObserved = true, ControlMode = "Agent", Binding = binding, HostLabel = "Praha-01",
            RestartEnabled = null, RestartPersisted = null
        };
        var report = new AgentObservation(101, node.NodeId, "Praha-01", AgentLink.Live, AgentProcess.Running, frame.ServerNow)
            { RegisteredId = binding.RegisteredId, ControllableIdentity = binding.ProcessIdentity };
        session.Frame = frame with { Services = frame.Services.SetItem(101, service),
            Types = frame.Types.SetItem(service.TypeId, "World"),
            AgentServices = frame.AgentServices.SetItem(101, report) };
        var vm = new Workspace { EnvironmentName = "Praha-01", JournalRoot = Directory.CreateTempSubdirectory().FullName };
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        try
        {
            vm.Services.Selected = vm.Services.Rows.Single(s => s.Id == 101);
            Assert.False(vm.CanStop || vm.CanStart || vm.DockerRestart);
            session.Permissions = ["services.read", "operations.read.own", "agents.control", "agents.read", "services.stop"];
            await vm.Tick();
            Assert.True(vm.DockerStop);
            Assert.False(vm.DockerRestart || vm.CanAuto || vm.CanReconnect);
            session.Permissions = [.. session.Permissions, "services.start"];
            await vm.Tick();
            Assert.True(vm.DockerRestart);
            Assert.True(vm.Services.Selected!.IsWorld);
            Dispatcher.UIThread.RunJobs();
            Render(window, "remote-control-860");
            await vm.PreviewServiceCommand.ExecuteAsync("Restart");
            Assert.True(vm.Reviewing);
            Assert.Contains("Praha-01", vm.ReviewTitle);
            Assert.Equal("Restart", vm.ReviewPolicyHeading);
            Assert.Contains("4OpenAgent", vm.ReviewSummary);
            Assert.Contains("odpojit hráče", vm.ReviewWarning);
            Assert.Equal(0, session.Submissions);
            Render(window, "remote-review-860");
            session.Frame = session.Frame with { AgentServices = frame.AgentServices.SetItem(101, report with { Link = AgentLink.Delayed }) };
            await vm.Tick();
            Assert.False(vm.Reviewing || vm.DockerRestart || vm.CanStop);
            await vm.ConfirmServiceCommand.ExecuteAsync(null);
            Assert.Equal(0, session.Submissions);
            session.Frame = session.Frame with { AgentServices = frame.AgentServices.SetItem(101, report) };
            await vm.Tick();
            await vm.PreviewServiceCommand.ExecuteAsync("Stop");
            session.Permissions = session.Permissions.Where(p => p != "agents.control").ToArray();
            await vm.Tick();
            Assert.False(vm.Reviewing || vm.CanStop);
            session.Permissions = [.. session.Permissions, "agents.control"];
            await vm.Tick();
            await vm.PreviewServiceCommand.ExecuteAsync("Stop");
            await vm.ConfirmServiceCommand.ExecuteAsync(null);
            Assert.Equal(1, session.Submissions);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task RecoveryAndMaintenanceExplainTheImpactAndInvalidateAChangedReview()
    {
        var node = new AgentTarget("lab", Guid.NewGuid(), 1281);
        var session = new ManagementSession { ControlTarget = node };
        var frame = session.Frame!;
        var binding = ServiceBinding.Remote(node.NodeId, Guid.NewGuid(), Guid.NewGuid());
        binding = binding with { Actions = binding.Actions | ServiceActions.Recovery | ServiceActions.Maintenance };
        var settings = new AgentAutomation(Guid.NewGuid(), true, false);
        var service = frame.Services[101] with
        {
            TypeId = (byte)InstanceServiceKind.World, AgentObserved = true, ControlMode = "Agent", Binding = binding, HostLabel = "Praha-01",
            Automation = settings, RestartEnabled = null, RestartPersisted = null
        };
        var report = new AgentObservation(101, node.NodeId, "Praha-01", AgentLink.Live, AgentProcess.Running, frame.ServerNow)
            { RegisteredId = binding.RegisteredId, ControllableIdentity = binding.ProcessIdentity };
        session.Frame = frame with { Services = frame.Services.SetItem(101, service),
            Types = frame.Types.SetItem(service.TypeId, "World"),
            AgentServices = frame.AgentServices.SetItem(101, report) };
        var vm = new Workspace { EnvironmentName = "Praha-01", JournalRoot = Directory.CreateTempSubdirectory().FullName };
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        try
        {
            vm.Services.Selected = vm.Services.Rows.Single(s => s.Id == 101);
            Assert.False(vm.CanManageAutomation);
            session.Permissions = [.. session.Permissions, "agents.control", "agents.read", "agents.automation"];
            await vm.Tick();
            Assert.True(vm.CanManageAutomation);
            Assert.Contains("zapnutá", vm.ActionNotice);
            Assert.Equal("Automatická obnova", vm.Services.Selected!.RestartHeading);
            Assert.Contains("kontrolu", AutomationText.Describe(settings with { Hold = "ReviewRequired" }));
            Assert.Contains("Vypnout", vm.RecoveryLabel);
            Dispatcher.UIThread.RunJobs();
            Render(window, "recovery-860");
            await vm.PreviewServiceCommand.ExecuteAsync("Maintenance");
            Assert.True(vm.Reviewing);
            Assert.Contains("Map", vm.ReviewWarning);
            Assert.Contains("pozastaví", vm.ReviewSummary);
            Assert.Equal("Obnova", vm.ReviewPolicyHeading);
            Assert.Equal("Pozastaví se", Assert.Single(vm.ReviewRows).Restart);
            Assert.Equal(0, session.Submissions);
            Render(window, "maintenance-review-860");

            var maintenance = service with { Automation = settings with { Version = Guid.NewGuid(), Maintenance = true } };
            session.Frame = session.Frame with { Services = frame.Services.SetItem(101, maintenance) };
            await vm.Tick();
            Assert.False(vm.Reviewing);
            Assert.Contains("pozastavená", vm.ActionNotice);
            Assert.Contains("Ukončit", vm.MaintenanceLabel);
            Assert.Equal("Pozastavená", vm.Services.Selected!.Restart);
            Assert.Equal("Údržba", vm.Services.Selected!.Status);
            Assert.Equal("Údržba", vm.Services.Selected.StateLabel);
            Assert.Contains("Proces běží", vm.Services.Selected.StateExplanation);
            await vm.ConfirmServiceCommand.ExecuteAsync(null);
            Assert.Equal(0, session.Submissions);
            Render(window, "maintenance-active-860");
            await vm.PreviewServiceCommand.ExecuteAsync("Maintenance");
            Assert.Contains("Mapy", vm.ReviewWarning);
            Assert.Contains("World", vm.ReviewWarning);
            vm.CancelServiceCommand.Execute(null);
            await vm.PreviewServiceCommand.ExecuteAsync("Stop");
            Assert.Contains("vypne", vm.ReviewSummary);
            vm.CancelServiceCommand.Execute(null);
            await vm.PreviewServiceCommand.ExecuteAsync("Recovery");
            Assert.True(vm.Reviewing);
            Assert.False(session.Reviewed!.Enabled);
            await vm.ConfirmServiceCommand.ExecuteAsync(null);
            Assert.Equal(1, session.Submissions);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void PendingActionsAreIsolatedByAgentEvenForTheSameAccount()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var a = new ManagementSession { ControlTarget = new("lab", Guid.NewGuid(), 1281) };
            var b = new ManagementSession { OperatorId = a.OperatorId, ControlTarget = new("lab", Guid.NewGuid(), 1282) };
            var first = new ServiceJournal(root.FullName, a);
            first.Add(Guid.NewGuid());
            Assert.Single(first.Read());
            Assert.Empty(new ServiceJournal(root.FullName, b).Read());
        }
        finally { root.Delete(true); }
    }
}
