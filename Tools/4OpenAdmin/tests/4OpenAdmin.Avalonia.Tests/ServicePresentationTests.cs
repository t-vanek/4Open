using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using FourOpen.Admin.Client;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [Fact]
    public void SummaryDistinguishesFailuresStoppedServicesAndMissingMonitoring()
    {
        var f = DiagnosticFrame();
        var view = new ServicesViewModel();
        var down = Disconnect(f, 201);
        view.Update(down with { Services = down.Services
            .SetItem(103, f.Services[103] with { RestartPersisted = false })
            .SetItem(101, f.Services[101] with { StatusCode = 1, LinkState = "Disconnected", RestartEnabled = false }) });
        Assert.Equal(14, view.TotalCount);
        Assert.Equal(11, view.RunningCount);
        Assert.Equal(1, view.OutageCount);
        Assert.Equal(2, view.IssueCount);
        Assert.Equal(ServiceCondition.Stopped, view.Rows.Single(x => x.Id == 101).Condition);
        view.Grouping = "Podle provozu";
        Assert.StartsWith("Výpadek", view.Rows[0].Section);
        view.State = "Vyžaduje zásah";
        Assert.Equal(103u, Assert.Single(view.Rows).Id);
        view.Query = "Map";
        view.ScopeCommand.Execute("outages");
        Assert.Equal(201u, Assert.Single(view.Rows).Id);
        view.ScopeCommand.Execute("attention");
        Assert.Equal(2, view.Rows.Count);
        view.ScopeCommand.Execute("running");
        Assert.Equal(11, view.Rows.Count);
        view.ShowUnverifiedCommand.Execute(null);
        Assert.False(view.OnlyRunning);
        view.ScopeCommand.Execute("outages");
        view.Update(down with { Source = MonitoringSource.Offline });
        Assert.Equal(201u, Assert.Single(view.Rows).Id);
        Assert.True(view.OnlyOutages);
        view.ScopeCommand.Execute("all");
        Assert.Equal(14, view.Rows.Count);
        Assert.Equal("—", view.OutageText);
        Assert.Equal("—", view.RunningText);
        Assert.All(view.Rows, row => Assert.Equal(ServiceCondition.Unknown, row.Condition));
    }

    [AvaloniaFact]
    public async Task TopologyShowsSourceAndDependentsWithoutSendingRequests()
    {
        var f = DiagnosticFrame();
        var session = new ManagementSession { Frame = f };
        var vm = new Workspace { EnvironmentName = "4Open • Test" };
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = 1440, Height = 920 };
        window.Show();
        var view = vm.Services;
        Render(window, "overview");
        view.Topology = true;
        Assert.Equal(101u, view.GraphFocus!.Id);
        Assert.Equal(2, view.Downstream.Length);
        Render(window, "world-graph");
        view.BrowseGraphCommand.Execute("next");
        Assert.Equal(102u, view.GraphFocus!.Id);
        Assert.Null(view.Selected);
        view.BrowseGraphCommand.Execute("prev");
        Assert.Equal(101u, view.GraphFocus!.Id);
        view.FocusServiceCommand.Execute(103u);
        Assert.Equal(101u, Assert.Single(view.Upstream).Id);
        Assert.True(view.Upstream[0].Warning);
        Assert.Contains("Registrace", view.Upstream[0].Relation);
        view.FocusServiceCommand.Execute(201u);
        Assert.True(view.HasNextNodes);
        var first = view.Downstream[0].Id;
        view.PageNodesCommand.Execute("next");
        Assert.NotEqual(first, view.Downstream[0].Id);
        Assert.True(view.HasPreviousNodes);
        Render(window, "connections");
        view.Query = "World 01";
        Assert.Equal(101u, view.GraphFocus!.Id);
        Assert.Null(view.Selected);
        session.Online = false;
        await vm.Tick();
        Assert.False(view.GraphAvailable);
        Assert.Empty(view.Downstream);
        Assert.Equal(0, session.Submissions + session.Reads);
        window.Close();
    }

    [AvaloniaFact]
    public async Task RepairPreviewsTheExistingSettingWithoutEnablingRestartOrSubmitting()
    {
        var session = new ManagementSession { Frame = HealthyFrame() };
        var f = session.Frame!;
        var map = f.Services[103] with { RestartEnabled = false, RestartPersisted = false };
        session.Frame = f with { Services = f.Services.SetItem(103, map) };
        var vm = new Workspace();
        await vm.Attach(session);
        vm.Services.OpenPriorityCommand.Execute(null);
        await vm.PreviewServiceCommand.ExecuteAsync("RepairRestart");
        Assert.True(vm.Reviewing);
        Assert.Equal(103u, session.Reviewed!.ServiceId);
        Assert.Equal("RestartPolicy", session.Reviewed.Action);
        Assert.False(session.Reviewed.Enabled);
        Assert.Equal("Opravit uložení restartu", vm.ConfirmLabel);
        Assert.Equal(0, session.Submissions);
    }

    [AvaloniaFact]
    public async Task ARepairThatWasAlreadySavedCannotBecomeARestartToggle()
    {
        var session = new ManagementSession { Frame = HealthyFrame() };
        var f = session.Frame!;
        session.Frame = f with { Services = f.Services.SetItem(103, f.Services[103] with { RestartPersisted = false }) };
        var vm = new Workspace();
        await vm.Attach(session);
        Assert.Equal("Přejít k opravě", vm.Services.PriorityAction);
        vm.Services.OpenPriorityCommand.Execute(null);
        Assert.True(vm.RepairRestart);
        session.Frame = f;
        await vm.PreviewServiceCommand.ExecuteAsync("RepairRestart");
        Assert.Contains("už je uložené", vm.Message);
        Assert.Null(session.Reviewed);
        Assert.False(vm.Reviewing);
        Assert.Equal(0, session.Submissions);
    }

    [AvaloniaFact]
    public async Task DetailsShowRecentChangesOnceAndForgetThemOnNewServerEpoch()
    {
        var f = DiagnosticFrame();
        var session = new ManagementSession { Frame = f };
        var vm = new Workspace { EnvironmentName = "4Open • Test" };
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = 1380, Height = 850 };
        window.Show();
        var view = vm.Services;
        view.Selected = view.Rows.First();
        var row = view.Selected;
        Assert.Single(row.Timeline);
        for (int i = 0; i < 32; ++i)
        {
            var next = i % 2 == 0 ? Disconnect(f, 101) : f;
            session.Frame = next with { CapturedAt = f.CapturedAt.AddSeconds(i + 1), SampleSequence = 20 + i };
            await vm.Tick();
            await vm.Tick();
        }
        Assert.Equal(30, row.Timeline.Length);
        Assert.Equal("V provozu", row.Timeline[0].Title);
        Assert.Equal("Výpadek", row.Timeline[1].Title);
        view.TabCommand.Execute("history");
        Render(window, "service-history");
        session.Frame = f with { Cursor = new(Guid.NewGuid(), 1) };
        await vm.Tick();
        Assert.Null(view.Selected);
        Assert.True(vm.ServiceUnavailable);
        Assert.False(vm.CanGoBack);
        Assert.Single(view.Rows.Single(r => r.Id == row.Id).Timeline);
        window.Close();
    }
}
