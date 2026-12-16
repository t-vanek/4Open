using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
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
        Assert.Equal(201u, view.PriorityService!.Id);
        Assert.Equal("Prověřit spojení", view.PriorityAction);
        session.Frame = failed with { Services = failed.Services.SetItem(201, failed.Services[201] with { LinkState = "Connected" }) };
        await vm.Tick();
        Assert.Equal(102u, view.PriorityService!.Id);
        session.Frame = session.Frame with { Samples = f.Samples };
        await vm.Tick();
        Assert.Equal(103u, view.PriorityService!.Id);
        Assert.Equal("Ke kontrole", view.PriorityService.VisibleStatus);
        Assert.Contains("Opravit uložení", view.PriorityService.Issue!.Next);
        var window = new ModuleTestWindow(vm) { Width = 1380, Height = 850 };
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
        session.Frame = failed;
        await vm.Tick();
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
    public async Task MonitoringOutageKeepsFilteredIncidentAndReevaluatesItOnRecovery()
    {
        var frame = HealthyFrame();
        var session = new ManagementSession { Frame = Disconnect(frame, 103) };
        var vm = new Workspace { EnvironmentName = "4Open • Test" };
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        var view = vm.Services;
        view.ScopeCommand.Execute("attention");
        view.Query = "Spojení přerušeno";
        var map = view.Selected = Assert.Single(view.Rows);
        Assert.Equal(103u, map.Id);
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        Assert.True(vm.Reviewing);

        session.Online = false;
        await vm.Tick();
        Assert.False(vm.Reviewing);
        Assert.False(vm.CanStart || vm.CanStop || vm.CanReconnect || vm.CanRestart || vm.CanAuto);
        Assert.Contains("Spojení s Orchestratorem přerušeno", view.Message);
        Assert.Contains("Připojuji se znovu na pozadí", view.Message);
        Assert.True(vm.SignedIn);
        Assert.Null(view.PriorityService);
        Assert.Null(map.Issue);
        Assert.Equal("Neověřeno", map.StateLabel);
        Assert.Same(map, Assert.Single(view.Rows));
        Assert.Same(map, view.Selected);
        view.CloseDetailCommand.Execute(null);
        view.State = "Odpojeno";
        Assert.Same(map, Assert.Single(view.Rows));
        Render(window, "attention-offline");

        session.Frame = Disconnect(frame, 202) with { Generation = frame.Generation + 1 };
        session.Online = true;
        await vm.Tick();
        Assert.True(view.Live);
        Assert.DoesNotContain("na pozadí", view.Message);
        Assert.True(vm.SignedIn);
        Assert.True(view.OnlyProblems);
        Assert.Equal("Spojení přerušeno", view.Query);
        Assert.Equal("Odpojeno", view.State);
        Assert.Equal(202u, Assert.Single(view.Rows).Id);
        Assert.Same(view.PriorityService, view.Rows[0]);
        Assert.False(vm.Reviewing);
        Assert.Equal(0, session.Submissions);
        Render(window, "attention-recovered");
        window.Close();
    }

    [Fact]
    public void DelayedMonitoringKeepsTimeoutThatBeganAfterTheLastCapture()
    {
        var frame = HealthyFrame();
        var view = new ServicesViewModel();
        // The reply was still fresh at capture, then crossed the 60 s limit before the outage.
        var timedOut = frame with
        {
            CapturedAt = frame.ServerNow,
            ServerNow = frame.ServerNow.AddSeconds(2),
            Samples = frame.Samples.SetItem(103, frame.Samples[103] with { ReceivedAt = frame.ServerNow.AddSeconds(-59) })
        };
        view.Update(timedOut);
        view.ScopeCommand.Execute("attention");
        view.Query = "Výpadek";
        view.State = "Bez odezvy";
        Assert.Equal(103u, Assert.Single(view.Rows).Id);
        view.Update(timedOut with { Source = MonitoringSource.Delayed });
        Assert.Equal(103u, Assert.Single(view.Rows).Id);
        Assert.Null(view.PriorityService);
        view.Update(timedOut with { Samples = frame.Samples });
        Assert.Empty(view.Rows);
    }

    [AvaloniaFact]
    public Task PartialStopStaysInOverviewAndOpensItsOwnResultWithoutResending() => CheckPartialStop(false);

    [AvaloniaFact]
    public Task LostStopReplyStillIdentifiesTheFailedMapWithoutResending() => CheckPartialStop(true);

    private static async Task CheckPartialStop(bool loseReply)
    {
        var session = new ManagementSession { Frame = HealthyFrame(), LoseReply = loseReply };
        var vm = new Workspace { JournalRoot = Directory.CreateTempSubdirectory().FullName, EnvironmentName = "4Open • Test" };
        await vm.Attach(session);
        vm.Services.Selected = vm.Services.Rows.First();
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        Assert.Equal(0, vm.Page);
        Assert.Contains("World 01", vm.SubmissionText);
        if (loseReply) Assert.Contains("bez opakování", vm.SubmissionText);
        Assert.Equal(1, session.Submissions);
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
        var window = new ModuleTestWindow(vm) { Width = 1380, Height = 850 };
        window.Show();
        Render(window, loseReply ? "action-result-lost" : "action-result");
        session.AllowedServiceGroups = [2];
        await vm.Tick();
        Assert.DoesNotContain("znovu uložte", vm.OperationWarning!.Context);
        Assert.Equal("Otevřít službu", vm.Services.PriorityAction);
        session.AllowedServiceGroups = [1];
        await vm.Tick();
        Assert.Equal("Přejít k opravě", vm.Services.PriorityAction);
        var reads = session.Reads;
        Assert.Equal(1, reads);
        vm.OpenOperationWarningCommand.Execute(null);
        Assert.Equal(3, vm.Page);
        Assert.Equal(session.Saved!.Result.OperationId, vm.Operations.Detail!.Id);
        Assert.Null(vm.OperationWarning);
        Assert.False(vm.Services.CombinedRestart);
        Assert.True(vm.Services.ShowPriority);
        vm.Page = 0;
        Assert.Equal(103u, vm.Services.PriorityService!.Id);
        vm.Services.OpenPriorityCommand.Execute(null);
        await vm.PreviewServiceCommand.ExecuteAsync("RepairRestart");
        Assert.True(vm.Reviewing);
        Assert.Equal(103u, session.Reviewed!.ServiceId);
        Assert.False(session.Reviewed.Enabled);
        Render(window, loseReply ? "action-repair-lost" : "action-repair");
        vm.CancelServiceCommand.Execute(null);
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
        row.Update(f, service with { RestartEnabled = null }, ["services.read", "operations.read.own", "services.restart-policy.write"]);
        Assert.Null(row.Issue!.ActionLabel);
        Assert.DoesNotContain("Opravit uložení", row.Issue.Next);
        row.Update(f, service with { RestartPersisted = true, RestartEnabled = false, StatusCode = 1, LinkState = "Disconnected" });
        Assert.False(row.HasIssue);
    }

    [AvaloniaFact]
    public async Task ServiceScopeControlsGuidancePreviewsAndConfirmationButKeepsMonitoring()
    {
        var f = HealthyFrame();
        var session = new ManagementSession
        {
            Frame = f with { Services = f.Services.SetItem(103, f.Services[103] with { RestartPersisted = false }) },
            AllowedServiceGroups = [2]
        };
        var vm = new Workspace { EnvironmentName = "4Open • Test" };
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = 1200, Height = 800 };
        window.Show();
        var view = vm.Services;
        Assert.Equal(f.Services.Count, view.Rows.Count);
        view.OpenPriorityCommand.Execute(null);
        Assert.Equal(103u, view.Selected!.Id);
        Assert.Contains("Požádejte správce", view.PriorityService!.Issue!.Next);
        Assert.Equal("Otevřít službu", view.PriorityAction);
        Assert.False(vm.CanAuto || vm.CanStart || vm.CanStop || vm.CanRestart || vm.CanReconnect);
        Assert.Contains("Pouze čtení", vm.ActionNotice);
        await vm.PreviewServiceCommand.ExecuteAsync("RepairRestart");
        await vm.PreviewServiceCommand.ExecuteAsync("AutoStart");
        Assert.Null(session.Reviewed);
        Render(window, "group-read-only");
        view.CloseDetailCommand.Execute(null);
        view.Selected = view.Rows.Single(r => r.Id == 202);
        Assert.True(vm.CanStop);
        Assert.False(vm.CanAuto);
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        Assert.True(vm.Reviewing);
        session.AllowedServiceGroups = [];
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        Assert.False(vm.Reviewing);
        Assert.Equal(0, session.Submissions);
        window.Close();
    }

    [AvaloniaFact]
    public async Task RestartRepairIsAnAvailableActionEvenWithOnlyTheRepairPermission()
    {
        var f = HealthyFrame();
        var session = new ManagementSession
        {
            Frame = f with { Services = f.Services.SetItem(103, f.Services[103] with { RestartPersisted = false }) },
            Permissions = ["services.read", "operations.read.own", "services.restart-policy.write"],
            AllowedServiceGroups = [1]
        };
        var vm = new Workspace();
        await vm.Attach(session);
        vm.Services.OpenPriorityCommand.Execute(null);
        Assert.True(vm.RepairRestart);
        Assert.Empty(vm.ActionNotice);
        Assert.Equal("Přejít k opravě", vm.Services.PriorityAction);
        var window = new ModuleTestWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        Render(window, "group-repair-only");
        window.Close();
    }
}
