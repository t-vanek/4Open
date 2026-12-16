using Avalonia.Headless.XUnit;
using Avalonia.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using System.Collections.Immutable;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    private static void AdvanceProgress(ManagementSession session, ServiceReadiness status, int seconds)
    {
        var report = session.Saved!;
        var frame = session.Frame!;
        var at = report.AcceptedUtc.AddSeconds(seconds);
        var target = report.Plan.ServiceId;
        var ready = status == ServiceReadiness.Ready;
        session.Frame = frame with
        {
            CapturedAt = at, ServerNow = at,
            AgentServices = frame.AgentServices.ToImmutableDictionary(p => p.Key, p => p.Value with { LastReportUtc = at }),
            Samples = frame.Samples.ToImmutableDictionary(p => p.Key, p => p.Value with { ReceivedAt = at })
        };
        session.Saved = report with
        {
            InstanceReserved = false,
            Verification = new(report.Result.OperationId, target, status,
            [
                new(VerificationKind.Process, VerificationState.Confirmed, target, "World 01", at),
                new(VerificationKind.Response, VerificationState.Confirmed, target, "World 01", at),
                new(VerificationKind.Registration, VerificationState.Confirmed, 103, "Map 01", at),
                new(VerificationKind.Registration, ready ? VerificationState.Confirmed : VerificationState.Missing, 104, "Map 02", at)
            ], at)
        };
    }

    [AvaloniaTheory]
    [InlineData(1200, 800, ServiceReadiness.Ready)]
    [InlineData(860, 650, ServiceReadiness.Degraded)]
    public async Task ServiceProgressCanBeHiddenAndReopenedAndOneAlertFollowsTheOperation(int width, int height,
        ServiceReadiness final)
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        session.VerificationPending = true;
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = width, Height = height };
        window.Show();
        try
        {
            Assert.True(vm.InspectTarget(101));
            ClickDomain(window, "ManageService");
            ClickDomain(window, "RestartContainer");
            ClickDomain(window, "ConfirmService");
            Assert.True(vm.ProgressOpen && !vm.PanelOpen);
            AdvanceProgress(session, ServiceReadiness.Pending, 16);
            await vm.Tick();
            var id = session.Saved!.Result.OperationId;
            NotificationEntry Alert() => Assert.Single(vm.Notifications.Center.Entries, n => n.OperationId == id);
            var alert = Alert().Id;
            Assert.True(vm.ProgressPending);
            Assert.Equal("Ověřujeme provoz", Assert.Single(vm.History).Caption);
            Assert.Contains("registrace", vm.ProgressDetail);
            Render(window, $"verification-wait-{width}");
            ClickDomain(window, "HideProgressButton");
            Assert.False(vm.ProgressOpen);
            Assert.True(vm.InspectTarget(103));
            ClickDomain(window, "ReopenProgress");
            Assert.Contains("World 01", vm.ProgressTitle);
            Assert.Equal(103u, vm.Services.Selected!.Id);
            AdvanceProgress(session, final, final == ServiceReadiness.Ready ? 21 : 63);
            await vm.Tick();
            Assert.Equal(alert, Alert().Id);
            Assert.False(vm.ProgressPending);
            Assert.Equal(final == ServiceReadiness.Ready, Alert().Resolved);
            Assert.Equal(1, session.Submissions);
            Assert.Empty(new ServiceJournal(vm.JournalRoot, session).Read());
            Render(window, $"verification-result-{width}");
            if (final == ServiceReadiness.Degraded)
            {
                Assert.Equal("Omezený provoz", vm.History[0].Caption);
                ClickDomain(window, "HideProgressButton");
                Assert.True(vm.ShowWarningBanner);
                ClickDomain(window, "ReopenWarningProgress");
                Assert.False(vm.ShowWarningBanner);
                ClickDomain(window, "ProgressDependencies");
                Assert.True(vm.Services.PolicyTab);
                Assert.Equal(101u, vm.Services.Selected!.Id);
            }
            else
            {
                Assert.Equal("V provozu", vm.History[0].Caption);
                Press(window, PhysicalKey.Escape);
                Assert.False(vm.ProgressOpen);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ServiceProgressRetainsReservationAfterReadingAlertAndReconcilesOnlyByOriginalId()
    {
        var session = PanelSession();
        var vm = PanelWorkspace();
        await vm.Attach(session);
        Assert.True(vm.InspectTarget(101));
        await vm.PreviewServiceCommand.ExecuteAsync("Restart");
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        var report = session.Saved!;
        session.Saved = report with
        {
            Result = report.Result with { State = "Unknown", ReasonCode = "ReviewRequired" }, InstanceReserved = true
        };
        await vm.Tick();
        vm.Notifications.ReadAllCommand.Execute(null);
        Assert.Equal(report.Result.OperationId, vm.OperationWarning!.OperationId);
        Assert.True(vm.OperationWarning.Active);
        Assert.Single(new ServiceJournal(vm.JournalRoot, session).Read());
        session.Saved = report;
        AdvanceProgress(session, ServiceReadiness.Ready, 10);
        await vm.Tick();
        Assert.Null(vm.OperationWarning);
        Assert.True(Assert.Single(vm.Notifications.Center.Entries, n => n.OperationId == report.Result.OperationId).Resolved);
        Assert.Empty(new ServiceJournal(vm.JournalRoot, session).Read());
        Assert.Equal(1, session.Submissions);
        await vm.Close();
    }
}
