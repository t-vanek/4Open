using System.Collections.Immutable;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;
using Sample = FourOpen.Orchestrator.Contracts.V2.ServiceSample;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    private sealed class DelayedSession : ManagementSession
    {
        public readonly TaskCompletionSource Preview = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<ServiceActionPlan> PreviewServiceActionAsync(ServiceActionQuery q, CancellationToken token)
        {
            var plan = await base.PreviewServiceActionAsync(q, token);
            await Preview.Task.WaitAsync(token);
            return plan;
        }

        public override async Task<Operation> ExecuteServiceActionAsync(ConfirmServiceAction cmd, CancellationToken token)
        {
            var result = await base.ExecuteServiceActionAsync(cmd, token);
            await Reply.Task.WaitAsync(token);
            return result;
        }
    }

    [AvaloniaFact]
    public async Task ServicePanelIgnoresDismissedPreviewAndKeepsTheOriginalSubmissionWhileWaiting()
    {
        var vm = PanelWorkspace();
        var session = new DelayedSession();
        await vm.Attach(session);
        Assert.True(vm.InspectTarget(101));
        vm.ManageServiceCommand.Execute(null);
        var pending = vm.PreviewServiceCommand.ExecuteAsync("Reconnect");
        Assert.True(vm.Busy);
        vm.CloseServicePanelCommand.Execute(null);
        session.Preview.SetResult();
        await pending;
        Assert.False(vm.PanelOpen);
        Assert.Equal(0, session.Submissions);

        vm.ManageServiceCommand.Execute(null);
        await vm.PreviewServiceCommand.ExecuteAsync("Reconnect");
        Assert.True(vm.Reviewing);
        var submit = vm.ConfirmServiceCommand.ExecuteAsync(null);
        Assert.True(vm.SubmittingService && vm.ProgressOpen);
        Assert.False(vm.PanelOpen);
        Assert.True(vm.InspectTarget(103));
        Assert.False(vm.ProgressOpen);
        vm.ShowProgressCommand.Execute(null);
        Assert.True(vm.ProgressOpen);
        Assert.Contains("World 01", vm.ProgressTitle);
        vm.HideProgressCommand.Execute(null);
        Assert.True(vm.SubmittingService);
        Assert.Contains("World 01", vm.SubmissionText);
        session.Reply.SetResult();
        await submit;
        Assert.False(vm.PanelOpen);
        Assert.Equal(1, session.Submissions);
        Assert.Equal(session.Saved!.Result.OperationId, Assert.Single(vm.History).Id);
        await vm.Close();
    }

    private static ManagementSession PanelSession()
    {
        var node = new AgentTarget("lab", Guid.NewGuid(), 1281);
        var session = new ManagementSession { ControlTarget = node };
        session.Permissions = [.. session.Permissions, "agents.control", "agents.read", "agents.automation"];
        var frame = HealthyFrame();
        Service[] items =
        [
            new(101, 1, 3, 1, 1, "World 01", 4, "Connected"),
            new(103, 1, 4, 1, 1, "Map 01", 4, "Connected"),
            new(104, 1, 4, 2, 1, "Map 02", 4, "Connected"),
            new(513, 0, 2, 1, 1, "Login", 4, "Connected") { Activity = ServiceActivity.Connections },
            new(1281, 0, 5, 1, 1, "Patch", 4, "Connected") { Activity = ServiceActivity.Connections },
            new(1793, 0, 7, 1, 1, "TLog", 4, "Connected") { Activity = ServiceActivity.LogEvents }
        ];
        var services = items.Select(s =>
        {
            var binding = ServiceBinding.Remote(node.NodeId, Guid.NewGuid(), Guid.NewGuid());
            return s with
            {
                AgentObserved = true, ControlMode = "Agent", HostLabel = "Praha-01", LinkGeneration = 3,
                Binding = binding with { Actions = binding.Actions | ServiceActions.Recovery | ServiceActions.Maintenance },
                Automation = new(Guid.NewGuid(), true, false)
            };
        }).ToImmutableDictionary(s => s.Id);
        session.Frame = frame with
        {
            Groups = frame.Groups.SetItem(1, "Lapiris"), Services = services,
            Types = Enum.GetValues<InstanceServiceKind>().ToImmutableDictionary(t => (byte)t, t => t.ToString()),
            AgentServices = services.Values.ToImmutableDictionary(s => s.Id, s =>
                new AgentObservation(s.Id, node.NodeId, "Praha-01", AgentLink.Live, AgentProcess.Running, frame.ServerNow)
                    { RegisteredId = s.Binding!.RegisteredId, ControllableIdentity = s.Binding.ProcessIdentity }),
            Samples = services.Values.ToImmutableDictionary(s => s.Id, s =>
                new Sample(s.Id, frame.ServerNow, 12, s.Id switch { 101 => 328u, 103 => 183u, 104 => 145u, _ => 0u },
                    0, 390, null, 6, 0, null) { LinkGeneration = 3 })
        };
        return session;
    }

    private static Workspace PanelWorkspace() => new()
    {
        EnvironmentName = "Praha-01", JournalRoot = Directory.CreateTempSubdirectory().FullName
    };

    [AvaloniaTheory]
    [InlineData(1200, 800)]
    [InlineData(860, 650)]
    public async Task ServicePanelKeepsScopeThroughSelectionReviewAndEscape(int width, int height)
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        var current = session.Frame!;
        for (int i = 60; i >= 0; i--)
        {
            var time = current.ServerNow.AddSeconds(-5 * i);
            var count = (uint)(328 - 2 * i + 19 * Math.Sin(i * .4) + 10 * Math.Sin(i * 1.7));
            session.Frame = current with
            {
                ServerNow = time, CapturedAt = time,
                AgentServices = current.AgentServices.ToImmutableDictionary(p => p.Key, p => p.Value with { LastReportUtc = time }),
                Samples = current.Samples.ToImmutableDictionary(p => p.Key, p => p.Value with
                    { ReceivedAt = time, Users = p.Key == 101 ? count : p.Value.Users })
            };
            if (i == 60) await vm.Attach(session);
            else await vm.Tick();
        }
        var window = new ModuleTestWindow(vm) { Width = width, Height = height };
        window.Show();
        try
        {
            Assert.True(vm.InspectTarget(101));
            Assert.Equal(6, vm.Services.NavigatorRows.Length);
            Assert.Equal(["Lapiris", "Společné služby"], vm.Services.NavigatorRows.Select(r => r.RailSection).OfType<string>());
            Assert.Equal([103u, 104u], vm.Services.RelatedServices.Select(r => r.Id));
            Assert.Equal(61, vm.Services.UsersSeries!.Points.Length);
            Render(window, $"panel-overview-{width}");
            bool Visible(string name) => window.GetVisualDescendants().OfType<Control>().Any(c => c.Name == name && c.IsEffectivelyVisible);
            Assert.Equal(width >= 1060, Visible("WideRail"));
            if (width < 1060)
            {
                ClickDomain(window, "chooseService");
                Assert.True(vm.ChoosingService && Visible("SmallRail"));
                Render(window, "panel-switcher-860");
                Press(window, PhysicalKey.Escape);
                Assert.False(vm.PanelOpen);
            }
            foreach (var tab in new[] { "PerformanceTabButton", "PolicyTabButton", "HistoryTabButton", "OverviewTabButton" })
            {
                ClickDomain(window, tab);
                Assert.True(Visible("ManageService"));
            }
            ClickDomain(window, "ManageService");
            Assert.True(vm.ManagingService);
            Assert.False(vm.InspectTarget(103));
            Assert.Contains("Lapiris", vm.PanelTarget);
            Assert.Contains("World 01", vm.PanelTarget);
            Render(window, $"panel-manage-{width}");
            ClickDomain(window, "RestartContainer");
            Assert.True(vm.Reviewing);
            Assert.Equal("Restart", session.Reviewed!.Action);
            Assert.False(session.Reviewed.WholeGroup);
            Assert.Equal(3, vm.ReviewRows.Length);
            Assert.Equal("328", Assert.Single(vm.ReviewRows, r => r.Stopping).Players);
            Assert.Same(vm.ReviewRows[0], vm.PrimaryImpact);
            Assert.True(vm.HasAffectedMaps);
            Assert.Equal(["183", "145"], vm.OtherImpacts.Select(r => r.Players));
            Assert.All(vm.ReviewRows.Skip(1), r => Assert.Equal("Bez zásahu", r.Process));
            Render(window, $"panel-restart-{width}");
            Press(window, PhysicalKey.Escape);
            Assert.True(vm.ManagingService && !vm.ShowingReview);
            ClickDomain(window, "AgentMaintenance");
            ClickDomain(window, "CancelReview");
            Assert.False(vm.PanelOpen);
            Assert.Equal(0, session.Submissions);
            Assert.Equal(101u, vm.Services.Selected!.Id);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ServicePanelNeverTurnsAnEndMaintenanceShortcutIntoStartingMaintenance()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        var frame = session.Frame!;
        session.Frame = frame with { Services = frame.Services.SetItem(101,
            frame.Services[101] with { Automation = new(Guid.NewGuid(), true, true) }) };
        await vm.Attach(session);
        Assert.True(vm.InspectTarget(101));
        Assert.True(vm.OfferEndMaintenance);
        session.Frame = frame;
        await vm.PreviewServiceCommand.ExecuteAsync("EndMaintenance");
        Assert.Null(session.Reviewed);
        Assert.False(vm.PanelOpen);
        Assert.Equal(0, session.Submissions);
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task ServicePanelSwitchingDoesNotResetTheTableOrReuseAStaleTarget()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        vm.Services.Query = "Map";
        vm.Services.SortCommand.Execute(ServiceColumn.Players);
        var order = vm.Services.Order;
        var rows = vm.Services.Rows.ToArray();
        Assert.Equal(2, rows.Length);
        Assert.True(vm.InspectTarget(103));
        var world = Assert.Single(vm.Services.RelatedServices);
        vm.SelectServiceCommand.Execute(world);
        Assert.Same(world, vm.Services.Selected);
        vm.OpenServiceListCommand.Execute(null);
        Assert.Null(vm.Services.Selected);
        Assert.Equal("Map", vm.Services.Query);
        Assert.Equal(order, vm.Services.Order);
        Assert.Equal(rows, vm.Services.Rows.ToArray());
        var frame = session.Frame!;
        session.Frame = frame with { Services = frame.Services.Remove(world.Id) };
        vm.SelectServiceCommand.Execute(world);
        Assert.Null(vm.Services.Selected);
        Assert.Equal(0, session.Submissions);
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task ServicePanelRequiresANewPreviewAfterExpiry()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        try
        {
            Assert.True(vm.InspectTarget(101));
            ClickDomain(window, "ManageService");
            ClickDomain(window, "AgentMaintenance");
            var plan = session.Reviewed!;
            // The plan expires while the monitoring connection continues reporting.
            var frame = session.Frame!;
            session.Frame = frame with
            {
                ServerNow = plan.ExpiresUtc, CapturedAt = plan.ExpiresUtc,
                AgentServices = frame.AgentServices.ToImmutableDictionary(p => p.Key, p => p.Value with { LastReportUtc = plan.ExpiresUtc }),
                Samples = frame.Samples.ToImmutableDictionary(p => p.Key, p => p.Value with { ReceivedAt = plan.ExpiresUtc })
            };
            await vm.Tick();
            Assert.True(vm.ReviewExpired && vm.ShowingReview);
            Assert.Empty(vm.ReviewRows);
            Render(window, "panel-expired-860");
            await vm.ConfirmServiceCommand.ExecuteAsync(null);
            Assert.Equal(0, session.Submissions);
            ClickDomain(window, "RenewService");
            Assert.NotEqual(plan.PlanId, session.Reviewed!.PlanId);
            Assert.True(vm.Reviewing && !vm.ImpactChanged);
            Assert.Equal(0, session.Submissions);
            await vm.ConfirmServiceCommand.ExecuteAsync(null);
            await vm.ConfirmServiceCommand.ExecuteAsync(null);
            Assert.Equal(1, session.Submissions);
            Assert.False(vm.PanelOpen);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ServicePanelGuidesMapToItsWorldWithoutSubmittingAndRespectsCurrentPermissions()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        var frame = session.Frame!;
        var world = frame.Services[101] with { StatusCode = 1, LinkState = "Disconnected",
            Automation = new(Guid.NewGuid(), false, false) };
        var map = frame.Services[103] with { StatusCode = 1, LinkState = "Disconnected",
            Automation = new(Guid.NewGuid(), true, false) { Hold = "World" } };
        session.Frame = frame with
        {
            Services = frame.Services.SetItem(101, world).SetItem(103, map),
            AgentServices = frame.AgentServices.SetItem(101, frame.AgentServices[101] with { Process = AgentProcess.Stopped })
                .SetItem(103, frame.AgentServices[103] with { Process = AgentProcess.Stopped })
        };
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        try
        {
            Assert.True(vm.InspectTarget(103));
            Assert.True(vm.OfferWorld);
            Assert.False(vm.OfferStart || vm.CanStart);
            vm.Services.NeedsAttentionOnly = true;
            Assert.Contains(vm.Services.NavigatorRows, r => r.Id == 103);
            Assert.DoesNotContain(vm.Services.NavigatorRows, r => r.Id == 513);
            Render(window, "panel-wait-860");
            ClickDomain(window, "OpenWorld");
            Assert.Equal(101u, vm.Services.Selected!.Id);
            Assert.True(vm.OfferStart);
            Assert.Contains("Automatická obnova je vypnutá", vm.NoticeText);
            Assert.Empty(vm.Services.Selected.AdditionalIssues);
            Render(window, "panel-stopped-860");
            ClickDomain(window, "StartService");
            Assert.Equal("Start", session.Reviewed!.Action);
            ClickDomain(window, "CancelReview");
            session.Frame = frame with { Services = frame.Services.SetItem(101,
                frame.Services[101] with { Automation = new(Guid.NewGuid(), true, true) }) };
            await vm.Tick();
            Assert.True(vm.OfferEndMaintenance);
            Render(window, "panel-maintenance-860");
            ClickDomain(window, "EndMaintenance");
            Assert.False(session.Reviewed.Enabled);
            ClickDomain(window, "ReviewBack");
            session.Permissions = ["services.read", "operations.read.own", "agents.read"];
            await vm.Tick();
            Assert.False(vm.PanelOpen || vm.HasServiceActions || vm.OfferEndMaintenance);
            Assert.Equal("Pouze čtení", vm.ServiceAccess);
            Assert.Equal(0, session.Submissions);
        }
        finally { window.Close(); }
    }
}
