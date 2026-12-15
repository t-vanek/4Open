using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FourOpen.Admin.Client;
using FourOpen.Control.Contracts.V2;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [AvaloniaFact]
    public async Task OverviewExplainsProblemsEvenOutsideFiltersAndOnlyOpensADetail()
    {
        var f = DiagnosticFrame();
        f = Disconnect(f, 201);
        var failed = f with
        {
            Services = f.Services.SetItem(103, f.Services[103] with { RestartPersisted = false }),
            Samples = f.Samples.SetItem(102, f.Samples[102] with { ReceivedAt = f.ServerNow.AddSeconds(-72) })
        };
        var session = new ManagementSession { Frame = failed };
        var vm = new Workspace { EnvironmentName = "4Open • Test" };
        await vm.Attach(session);
        var view = vm.Services;
        Assert.Equal(103u, view.PriorityService!.Id);
        Assert.Equal("Ke kontrole", view.PriorityService.VisibleStatus);
        Assert.Contains("Opravit uložení", view.PriorityService.Issue!.Next);
        var window = new MainWindow(vm) { Width = 1380, Height = 850 };
        window.Show();
        Render(window, "attention");
        view.Query = "World 01";
        Assert.Single(view.Rows);
        Assert.Contains("Map 01", view.PriorityTitle);
        view.OpenPriorityCommand.Execute(null);
        Assert.Equal(103u, view.Selected!.Id);
        Assert.True(vm.RepairRestart);
        window.UpdateLayout();
        Assert.True(window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RepairRestart").IsEffectivelyVisible);
        view.CloseDetailCommand.Execute(null);
        view.AllIssuesCommand.Execute(null);
        Assert.Equal(3, view.Rows.Count);
        window.Width = 860;
        window.Height = 650;
        Dispatcher.UIThread.RunJobs();
        Render(window, "attention-small");
        session.Online = false;
        await vm.Tick();
        Assert.Null(view.PriorityService);
        session.Frame = HealthyFrame();
        session.Online = true;
        await vm.Tick();
        Assert.Null(view.PriorityService);
        Assert.Empty(view.Rows);
        Assert.Equal(0, session.Submissions);
        window.Close();
    }

    [AvaloniaFact]
    public async Task PartialStopStaysInOverviewAndOpensItsOwnResultWithoutResending()
    {
        var session = new ManagementSession { Frame = HealthyFrame() };
        var vm = new Workspace { JournalRoot = Directory.CreateTempSubdirectory().FullName, EnvironmentName = "4Open • Test" };
        await vm.Attach(session);
        vm.Services.Selected = vm.Services.Rows.First();
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        Assert.Equal(0, vm.Page);
        Assert.Contains("World 01", vm.SubmissionText);
        var before = session.Frame!;
        session.Frame = before with
        {
            SampleSequence = before.SampleSequence + 1,
            Services = before.Services
                .SetItem(101, before.Services[101] with { StatusCode = 1, LinkState = "Disconnected", RestartEnabled = false })
                .SetItem(103, before.Services[103] with { RestartEnabled = false, RestartPersisted = false })
        };
        await vm.Tick();
        Assert.Empty(vm.SubmissionText);
        Assert.Contains("restartu", vm.OperationWarning!.Title);
        Assert.Contains("Proces World 01 byl zastaven", vm.OperationWarning.Context);
        Assert.Contains("U služby Map 01", vm.OperationWarning.Context);
        Assert.True(vm.Services.CombinedRestart);
        Assert.False(vm.Services.ShowPriority);
        Assert.Equal("Zastaveno", vm.Services.Selected!.Process);
        Assert.Equal(103u, vm.Services.PriorityService!.Id);
        var window = new MainWindow(vm) { Width = 1380, Height = 850 };
        window.Show();
        Render(window, "action-result");
        var reads = session.Reads;
        vm.OpenOperationWarningCommand.Execute(null);
        Assert.Equal(3, vm.Page);
        Assert.Equal(session.Saved!.Result.OperationId, vm.Operations.Detail!.Id);
        Assert.Null(vm.OperationWarning);
        Assert.False(vm.Services.CombinedRestart);
        Assert.True(vm.Services.ShowPriority);
        vm.Page = 0;
        Assert.Equal(103u, vm.Services.PriorityService!.Id);
        session.Frame = session.Frame with
        {
            Services = session.Frame.Services.SetItem(103, session.Frame.Services[103] with { RestartPersisted = true })
        };
        await vm.Tick();
        Assert.Null(vm.Services.PriorityService);
        Assert.Equal(1, session.Submissions);
        Assert.Equal(reads, session.Reads);
        window.Close();
    }

    [Fact]
    public void ReadOnlyGuidanceDoesNotOfferHiddenCommandsAndPlannedDowntimeIsQuiet()
    {
        var f = HealthyFrame();
        var service = f.Services[103] with { RestartPersisted = false };
        var row = new ServiceRowViewModel(103);
        row.Update(f, service, ["services.read"]);
        Assert.Contains("Požádejte správce", row.Issue!.Next);
        row.Update(f, service with { RestartPersisted = true, RestartEnabled = false, StatusCode = 1, LinkState = "Disconnected" });
        Assert.False(row.HasIssue);
    }
}
