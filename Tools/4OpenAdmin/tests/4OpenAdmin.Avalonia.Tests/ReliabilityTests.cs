using Avalonia.Headless.XUnit;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    private sealed class AuditSession : FakeSession, IOperatorSecurity
    {
        public bool SupportsSecurity { get; set; } = true;
        public TaskCompletionSource<SecurityPage>? Pending;
        public List<string> Requests { get; } = [];
        public int Reads;
        private readonly Guid Self = Guid.NewGuid(), Other = Guid.NewGuid();
        public Task<SecurityPage> SecurityAsync(SecurityQuery request, CancellationToken token = default)
        {
            Requests.Add(request.Action);
            Reads++;
            if (Pending != null) return Pending.Task;
            return Task.FromResult(new SecurityPage(Self, true, [new(Other, "OPERATOR.TEST", 1, true, Generation == 1, true, true, 1797113700, 0, 0, 10, false)], [], new()));
        }
    }

    [AvaloniaFact]
    public async Task RecoveryRefreshesVisibleAccountsOnce()
    {
        var vm = new Workspace();
        var session = new AuditSession();
        var window = new ModuleTestWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        await vm.Attach(session);
        vm.Page = 5;
        await vm.Security.RefreshCommand.ExecutionTask!;
        Assert.True(vm.Security.Users.Single().User.Online);
        vm.Security.Password = "test";
        session.Online = false;
        await vm.Tick();
        Assert.False(vm.Security.Current);
        Assert.Empty(vm.Security.Password);
        Assert.Contains("aktuální", vm.Security.Status);
        Render(window, "accounts-offline");
        await vm.Security.ApplyCommand.ExecuteAsync(null);
        session.Generation++;
        session.Online = true;
        await vm.Tick();
        await vm.Tick();
        var after = (session.Reads, vm.Security.Users.Single().Status);
        await vm.Close();
        window.Close();
        Assert.Equal((2, "Offline"), after);
        Assert.Equal(new[] { "List", "List" }, session.Requests);
    }

    [AvaloniaFact]
    public async Task RestartUsesLatestPlayerCount()
    {
        var session = DockerSession("services.start", "services.stop");
        var vm = new Workspace { JournalRoot = Directory.CreateTempSubdirectory().FullName };
        await vm.Attach(session);
        vm.Services.Selected = vm.Services.Rows.Single(row => row.Id == 101);
        await vm.PreviewServiceCommand.ExecuteAsync("Restart");
        var f = session.Frame!;
        var now = f.ServerNow.AddSeconds(1);
        session.Frame = f with { ServerNow = now, Samples = f.Samples.SetItem(101, new(101, now, 200, 200, 200, 200, null, 2, 0, null) { LinkGeneration = 3 }) };
        await vm.Tick();
        Assert.True(vm.Reviewing);
        Assert.Equal("200", vm.ReviewRows.Single().Players);
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        Assert.Equal(1, session.Submissions);
        await vm.Close();
    }

    [AvaloniaTheory]
    [InlineData(860, 650)]
    [InlineData(1200, 800)]
    [InlineData(1920, 1080)]
    public async Task OutageTakesPrecedenceOverFailedPersistence(int width, int height)
    {
        var session = new ManagementSession();
        var vm = new Workspace { JournalRoot = Directory.CreateTempSubdirectory().FullName };
        var f = HealthyFrame();
        session.Frame = f with { Services = f.Services.SetItem(101, f.Services[101] with { LinkState = "Disconnected", RestartPersisted = false }) };
        await vm.Attach(session);
        var win = new ModuleTestWindow(vm) { Width = width, Height = height };
        win.Show();
        Render(win, $"simultaneous-{width}");
        var row = vm.Services.Rows.Single(row => row.Id == 101);
        Assert.Equal(1, vm.Services.IssueCount);
        Assert.Equal("Nastavení restartu se neuložilo", Assert.Single(row.AdditionalIssues).Title);
        Assert.Equal(2, vm.Notifications.Active);
        vm.Services.OpenPriorityCommand.Execute(null);
        Render(win, $"simultaneous-detail-{width}");
        vm.Services.CloseDetailCommand.Execute(null);
        vm.Services.Query = "nastavení restartu";
        Assert.Same(row, Assert.Single(vm.Services.Rows));
        Assert.Equal("Výpadek", row.StateLabel);
        Assert.Equal("Spojení přerušeno", row.StateExplanation);
        Assert.Equal("Prověřit spojení", vm.Services.PriorityAction);
        session.Frame = f with { Services = f.Services.SetItem(101, f.Services[101] with { RestartPersisted = false }) };
        await vm.Tick();
        Assert.Equal("Nastavení restartu se neuložilo", row.Issue!.Title);
        Assert.Equal("Přejít k opravě", vm.Services.PriorityAction);
        Assert.Empty(row.AdditionalIssues);
        await vm.Close();
        win.Close();
    }
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateSecurityReplyCannotOverwriteNewPageOrRestoredSession(bool navigate)
    {
        var vm = new Workspace();
        var delayed = new TaskCompletionSource<SecurityPage>();
        var session = new AuditSession { Pending = delayed };
        await vm.Attach(session);
        vm.Page = 5;
        var pending = vm.Security.RefreshCommand.ExecutionTask!;
        Assert.True(vm.Security.Busy);
        session.Pending = null;
        if (navigate)
        {
            vm.Page = 0;
            vm.Page = 5;
        }
        else
        {
            session.Generation++;
            await vm.Tick();
        }
        await vm.Security.RefreshCommand.ExecutionTask!;
        Assert.Equal(2, session.Reads);
        delayed.SetResult(new(Guid.NewGuid(), false, [], [], new(), "old"));
        await pending;
        Assert.Empty(vm.Security.Secret);
        Assert.True(vm.Security.Admin);
        Assert.Single(vm.Security.Users);
        Assert.True(vm.Security.Current);
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task RevokedSecurityCapabilityClearsAccountsAndLeavesThePage()
    {
        var vm = new Workspace();
        var session = new AuditSession();
        await vm.Attach(session);
        vm.Page = 5;
        Assert.Single(vm.Security.Users);
        session.SupportsSecurity = false;
        session.Generation++;
        await vm.Tick();
        Assert.Equal(0, vm.Page);
        Assert.False(vm.Security.Admin || vm.Security.Supported || vm.Security.Current);
        Assert.Empty(vm.Security.Users);
        Assert.Single(session.Requests);
        await vm.Close();
    }

    [AvaloniaTheory]
    [InlineData(MonitoringSource.Offline)]
    [InlineData(MonitoringSource.Delayed)]
    [InlineData(MonitoringSource.Synchronizing)]
    public async Task OnlyLiveFramesRefreshAccountsAndOldSearchResultsStayMarked(MonitoringSource source)
    {
        var session = new AuditSession();
        var vm = new Workspace();
        await vm.Attach(session);
        vm.ItemGroup = vm.TargetGroups.First();
        vm.ItemId = "12080";
        await vm.FindCommand.ExecuteAsync(null);
        Assert.Single(vm.Matches);
        vm.Page = 5;
        var frame = session.ReadMonitoring();
        session.Frame = frame with { Source = source };
        await vm.Tick();
        await vm.Security.RefreshCommand.ExecuteAsync(null);
        Assert.Single(session.Requests);
        Assert.False(vm.Security.Current);
        Assert.True(vm.ResultsStale);
        session.Frame = frame;
        await vm.Tick();
        Assert.Equal(2, session.Reads);
        Assert.True(vm.ResultsStale);
        await vm.FindCommand.ExecuteAsync(null);
        Assert.False(vm.ResultsStale);
        await vm.Close();
    }

    [AvaloniaTheory]
    [InlineData("Restart", true, 860)]
    [InlineData("Restart", false, 1200)]
    [InlineData("Stop", true, 1200)]
    [InlineData("Stop", false, 860)]
    public async Task ChangedImpactRequiresNewPlanAndSeparateConfirmation(string action, bool lost, int width)
    {
        var session = DockerSession("services.start", "services.stop");
        var vm = new Workspace { JournalRoot = Directory.CreateTempSubdirectory().FullName };
        await vm.Attach(session);
        var win = new ModuleTestWindow(vm) { Width = width, Height = width == 860 ? 650 : 800 };
        win.Show();
        vm.Services.Selected = vm.Services.Rows.First(row => row.Id == 101);
        var f = session.Frame!;
        MonitoringFrame At(int seconds, uint players)
        {
            var now = f.ServerNow.AddSeconds(seconds);
            return f with
            {
                ServerNow = now,
                CapturedAt = now,
                Samples = f.Samples.SetItem(101,
                new(101, now, players, players, 0, 0, null, 1, 0, null) { LinkGeneration = 3 })
            };
        }
        session.Frame = At(0, 0);
        await vm.PreviewServiceCommand.ExecuteAsync(action);
        var first = session.Reviewed!.PlanId;
        Assert.Equal("0", Assert.Single(vm.ReviewRows).Players);
        session.Frame = lost ? At(0, 0) with { ServerNow = f.ServerNow.AddSeconds(6) } : At(1, 10);
        // Confirmation may win the race with the next timer tick.
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        Assert.True(vm.ImpactChanged && vm.Reviewing);
        Assert.Equal("Náhled už neplatí", vm.ReviewExpiry);
        Assert.Equal(lost ? "—" : "10", Assert.Single(vm.ReviewRows).Players);
        Assert.Equal(0, session.Submissions);
        Render(win, $"impact-{action}-{width}");
        session.Frame = At(7, 15);
        await vm.Tick();
        Assert.True(vm.ImpactChanged);
        await vm.RenewPreviewCommand.ExecuteAsync(null);
        Assert.False(vm.ImpactChanged);
        Assert.NotEqual(first, session.Reviewed!.PlanId);
        Assert.Equal(0, session.Submissions);
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        Assert.Equal(1, session.Submissions);
        await vm.Close();
        win.Close();
    }

    [AvaloniaFact]
    public async Task DistinctProblemsStayActiveAcrossReadAndMonitoringLossUntilVerified()
    {
        var frame = HealthyFrame();
        var session = new ManagementSession { Frame = frame };
        var vm = new Workspace();
        await vm.Attach(session);
        var bell = vm.Notifications;
        var failed = Disconnect(frame, 101);
        session.Frame = failed with { Services = failed.Services.SetItem(101, failed.Services[101] with { RestartPersisted = false }) };
        await vm.Tick();
        Assert.Equal(2, bell.Unread);
        var repair = bell.Items.Single(x => x.Problem?.Code == ServiceIssueCode.RestartNotSaved);
        bell.IsOpen = true;
        bell.OpenCommand.Execute(repair);
        bell.ReadAllCommand.Execute(null);
        Assert.Equal(2, bell.Active);
        Assert.Single(bell.Items, x => x.Acknowledged);
        session.Online = false;
        await vm.Tick();
        await vm.Tick();
        Assert.Single(bell.Items, x => x.Kind == NotificationKind.Connection);
        Assert.All(bell.Items.Where(x => x.Kind == NotificationKind.Service), x => Assert.Equal("Stav neověřen", x.Status));
        session.Online = true;
        await vm.Tick();
        Assert.Equal(2, bell.Active);
        Assert.True(bell.Items.Single(x => x.Id == repair.Id).Acknowledged);
        session.Frame = failed;
        await vm.Tick();
        Assert.True(bell.Items.Single(x => x.Id == repair.Id).Resolved);
        Assert.Equal(1, bell.Active);
        session.Frame = failed with { Services = failed.Services.SetItem(101, failed.Services[101] with { RestartPersisted = false }) };
        await vm.Tick();
        Assert.NotEqual(repair.Id, bell.Items.Single(x => x.Active && x.Problem != null).Id);
        await vm.Close();
    }
    [AvaloniaTheory]
    [InlineData("link")]
    [InlineData("generation")]
    [InlineData("epoch")]
    [InlineData("group")]
    [InlineData("offline")]
    [InlineData("expired")]
    [InlineData("container")]
    public async Task ABlockedPreviewCannotBeRenewedForADifferentTarget(string change)
    {
        var session = DockerSession("services.start", "services.stop");
        var vm = new Workspace();
        await vm.Attach(session);
        vm.Services.Selected = vm.Services.Rows.First(row => row.Id == 101);
        await vm.PreviewServiceCommand.ExecuteAsync("Restart");
        var original = session.Reviewed;
        var frame = session.Frame!;
        frame = frame with { ServerNow = frame.ServerNow.AddSeconds(6) };
        session.Frame = frame;
        await vm.Tick();
        Assert.True(vm.ImpactChanged);
        var world = frame.Services[101];
        session.Frame = change switch
        {
            "link" => frame with { Services = frame.Services.SetItem(101, world with { LinkGeneration = 4 }) },
            "generation" => frame with { Generation = 2 },
            "epoch" => frame with { Cursor = new(Guid.NewGuid(), 1) },
            "expired" => frame with { ServerNow = original!.ExpiresUtc },
            "container" => frame with { Services = frame.Services.SetItem(101, world with { HostLabel = "other" }) },
            _ => frame
        };
        if (change == "group") session.AllowedServiceGroups = [2];
        if (change == "offline") session.Online = false;
        await vm.RenewPreviewCommand.ExecuteAsync(null);
        Assert.Same(original, session.Reviewed);
        Assert.False(vm.ImpactChanged || vm.Reviewing);
        Assert.Equal(0, session.Submissions);
        await vm.Close();
    }

    [AvaloniaTheory]
    [InlineData(PolicyReason.InProgress)]
    [InlineData(PolicyReason.Cooldown)]
    [InlineData(PolicyReason.Maintenance)]
    [InlineData(PolicyReason.DependencyUnknown)]
    [InlineData(PolicyReason.Stale)]
    public async Task MissingDependencyEvidenceDoesNotReportRecovery(PolicyReason reason)
    {
        var f = DiagnosticFrame();
        var session = new ManagementSession { Frame = f };
        var vm = new Workspace();
        await vm.Attach(session);
        var failure = new ServiceAdvice(103, Recommendation.Blocked, PolicyReason.Dependency,
            [new(101, DependencyKind.RequiresHealthy, CheckState.Unmet)]);
        session.Frame = f with { Advice = f.Advice.SetItem(103, failure) };
        await vm.Tick();
        var entry = Assert.Single(vm.Notifications.Items);
        session.Frame = f with { Advice = f.Advice.SetItem(103, failure with { Reason = reason, Checks = [] }) };
        await vm.Tick();
        var waiting = Assert.Single(vm.Notifications.Items);
        Assert.True(waiting.Active);
        Assert.Equal("Stav neověřen", waiting.Status);
        Assert.Equal(entry.Id, waiting.Id);
        session.Frame = f with
        {
            Advice = f.Advice.SetItem(103, failure with
            { Reason = PolicyReason.None, Checks = [new(101, DependencyKind.RequiresHealthy, CheckState.Satisfied)] })
        };
        await vm.Tick();
        Assert.True(Assert.Single(vm.Notifications.Items).Resolved);
        await vm.Close();
    }

    [AvaloniaTheory]
    [InlineData(860, 650)]
    [InlineData(1200, 800)]
    [InlineData(1920, 1080)]
    public async Task MultipleDependenciesKeepDistinctTargetsAndCountOnlyOneService(int width, int height)
    {
        var f = DiagnosticFrame();
        var session = new ManagementSession { Frame = f };
        var vm = new Workspace();
        await vm.Attach(session);
        var failure = new ServiceAdvice(103, Recommendation.Blocked, PolicyReason.Dependency,
            [new(101, DependencyKind.RequiresHealthy, CheckState.Unmet),
             new(101, DependencyKind.Requires, CheckState.Unmet),
             new(102, DependencyKind.Wants, CheckState.Unmet)]);
        session.Frame = f with { Advice = f.Advice.SetItem(103, failure) };
        await vm.Tick();
        await vm.Tick();
        Assert.Equal(1, vm.Services.IssueCount);
        Assert.Equal(2, vm.Notifications.Active);
        var row = vm.Services.PriorityService!;
        Assert.Equal(101u, row.Issue!.Problem.RelatedServiceId);
        Assert.Equal(102u, Assert.Single(row.AdditionalIssues).Problem.RelatedServiceId);
        var win = new ModuleTestWindow(vm) { Width = width, Height = height };
        win.Show();
        vm.Notifications.IsOpen = true;
        Render(win, $"dependencies-bell-{width}");
        vm.Notifications.OpenCommand.Execute(vm.Notifications.Items.First());
        Assert.True(vm.Services.PolicyTab);
        Assert.Same(row, vm.Services.Selected);
        Assert.Equal(0, session.Submissions);
        await vm.Close();
        win.Close();
    }
}
