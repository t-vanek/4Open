using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;
using Sample = FourOpen.Orchestrator.Contracts.V2.ServiceSample;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    private static MonitoringFrame HealthyFrame(int count = 5)
    {
        var frame = new ManagementSession().Frame!;
        var services = frame.Services.Values.Concat(Enumerable.Range(6, count - 5).Select(i =>
            new Service((uint)(210 + i), 2, 3, 1, 1, $"Map {i - 3:00}", 4, "Connected")
            { ControlMode = "Managed", LinkGeneration = 3 })).ToImmutableDictionary(x => x.Id,
                x => x with { LinkState = "Connected" });
        var samples = services.Values.ToImmutableDictionary(x => x.Id, x =>
            new Sample(x.Id, frame.ServerNow, 0, x.TypeId == 2 ? 0 : x.Id % 151, 0, 187, null, 6, 0, null)
            { LinkGeneration = 3 });
        return frame with { Services = services, Samples = samples };
    }

    private static MonitoringFrame Disconnect(MonitoringFrame f, uint id) =>
        f with { Services = f.Services.SetItem(id, f.Services[id] with { LinkState = "Disconnected" }) };

    [Fact]
    public void BellTracksEpisodesAndRequiresTwoDistinctServiceReplies()
    {
        var center = new NotificationCenter();
        void Send(MonitoringFrame f) => center.Update(f, true, true, true);
        var frame = HealthyFrame();
        Send(frame with { Source = MonitoringSource.Synchronizing });
        var baseline = Disconnect(frame, 201);
        Send(baseline);
        Assert.False(Assert.Single(center.Entries).Unread);
        var sample = frame.Samples[202] with { ReceivedAt = frame.ServerNow.AddSeconds(-60) };
        var limit = baseline with { Samples = frame.Samples.SetItem(202, sample) };
        Send(limit);
        Assert.Single(center.Entries);
        var late = limit with { ServerNow = frame.ServerNow.AddSeconds(1) };
        for (int i = 0; i < 100; i++) Send(late);
        var issue = Assert.Single(center.Entries, x => x.Unread);
        Assert.Equal(202u, issue.ServiceId);
        center.Read();
        Send(late);
        Assert.All(center.Entries, x => Assert.True(x.Active && !x.Unread));
        Send(Disconnect(late, 202));
        var error = Assert.Single(center.Entries, x => x.Unread);
        Assert.True(error.Error);
        Assert.Equal(issue.Id, error.Id);
        center.Read();
        var first = baseline with { SampleSequence = 10 };
        Send(first);
        Send(first with { SampleSequence = 11 });
        Assert.Equal(2, center.Entries.Count(x => x.Active));
        Send(late); // older snapshot
        Assert.DoesNotContain(center.Entries, x => x.Unread);
        var second = first with { SampleSequence = 12, ServerNow = frame.ServerNow.AddSeconds(1),
            Samples = frame.Samples.SetItem(202, frame.Samples[202] with { ReceivedAt = frame.ServerNow.AddSeconds(1) }) };
        Send(second);
        Assert.True(center.Entries.Single(x => x.Id == issue.Id).Resolved);
        Send(Disconnect(second, 202));
        Assert.NotEqual(issue.Id, Assert.Single(center.Entries, x => x.Unread).Id);
    }

    [Fact]
    public void MonitoringOutageIsOneIncidentAndEpochSeedsQuietly()
    {
        var frame = HealthyFrame(200);
        var center = new NotificationCenter();
        void Send(MonitoringFrame f) => center.Update(f, true, true, true);
        Send(frame);
        var stale = frame with { Source = MonitoringSource.Delayed, ServerNow = frame.ServerNow.AddMinutes(2) };
        Send(stale);
        var incident = Assert.Single(center.Entries);
        Send(stale with { Source = MonitoringSource.Offline });
        Send(stale with { Source = MonitoringSource.Synchronizing });
        Assert.True(Assert.Single(center.Entries).Error);
        Send(frame with { Generation = 2 });
        Assert.Equal(incident.Id, Assert.Single(center.Entries).Id);
        Assert.True(center.Entries[0].Resolved);
        var reset = Disconnect(frame, 101) with { Generation = 3, Cursor = new(Guid.NewGuid(), 1) };
        Send(reset);
        Send(frame);
        Assert.False(Assert.Single(center.Entries).Unread);
        Send(reset with { Services = reset.Services.Remove(101) });
        Assert.Empty(center.Entries);
    }

    [Fact]
    public void PlannedStopIncompleteDataAndRepeatedResultsStayQuiet()
    {
        var frame = HealthyFrame();
        var vm = new NotificationCenterViewModel(_ => true);
        var center = vm.Center;
        center.Update(frame, true, true, true);
        var stopped = frame.Services[101] with { StatusCode = 1, LinkState = "Disconnected" };
        center.Update(frame with { Services = frame.Services.SetItem(101, stopped), Samples = frame.Samples.Clear() },
            true, true, true);
        Assert.Empty(vm.Items);
        center.Update(Disconnect(frame, 201), true, true, true);
        var id = Guid.NewGuid();
        void Result(string state) => center.Result(NotificationKind.Operation, id, state, "Stop", frame.ServerNow);
        Result("Failed");
        Assert.Single(vm.Items);
        center.Track(NotificationKind.Operation, id);
        Result("Accepted");
        Result("Unverified");
        Result("Unverified");
        Assert.Equal(2, vm.Total);
        Result("Applied");
        Assert.True(vm.Items[0].Resolved);
        for (var i = 0; i < 105; i++)
        {
            id = Guid.NewGuid();
            center.Track(NotificationKind.Operation, id);
            Result("Failed");
        }
        Assert.Equal(101, vm.Total);
        Assert.Equal("99+", vm.Badge);
        vm.Tab = "active";
        Assert.Single(vm.Items);
        vm.ReadAllCommand.Execute(null);
        Assert.Single(vm.Items);
        vm.Tab = "unread";
        Assert.Empty(vm.Items);
        center.Update(frame, false, false, false);
        Assert.Equal(0, vm.Total);
    }

    [AvaloniaFact]
    public async Task BellDoesNotReplayHistoryOrSendCommandsAndPurgesOnRevocation()
    {
        var rights = new List<string> { "services.read", "operations.read.own", "services.stop" };
        var session = new HistorySession { Permissions = rights, Frame = HealthyFrame() };
        var plan = await session.PreviewServiceActionAsync(new(Guid.NewGuid(), 101, "Stop"), default);
        await session.ExecuteServiceActionAsync(new(Guid.NewGuid(), Guid.NewGuid(), plan.PlanId), default);
        var vm = new Workspace { JournalRoot = Directory.CreateTempSubdirectory().FullName };
        await vm.Attach(session);
        vm.Page = 3;
        await vm.Operations.OpenCommand.ExecuteAsync(vm.Operations.Rows[0]);
        Assert.Empty(vm.Notifications.Items);
        vm.Page = 0;
        vm.Services.Selected = vm.Services.Rows.First();
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        await vm.Tick();
        var item = Assert.Single(vm.Notifications.Items);
        Assert.Contains("restartu", item.Title);
        vm.Page = 0;
        var queries = session.Queries.Count;
        var reads = session.Reads;
        vm.Notifications.IsOpen = true;
        vm.Notifications.OpenCommand.Execute(item);
        Assert.Equal(3, vm.Page);
        Assert.Equal(item.OperationId, vm.Operations.Detail!.Id);
        Assert.Equal(101u, vm.Operations.Member!.ServiceId);
        Assert.Equal(queries, session.Queries.Count);
        Assert.Equal(reads, session.Reads);
        Assert.Equal(2, session.Submissions);
        Assert.Equal(0, vm.Notifications.Unread);
        rights.Remove("operations.read.own");
        await vm.Tick();
        Assert.Empty(vm.Notifications.Items);
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task AnnouncementUncertaintyIsPrivateAndCorrectedByLookup()
    {
        var session = new FakeSession { LoseReply = true, Permissions = ["game.operations.read.own", "announcements.send"] };
        var vm = new Workspace();
        await vm.Attach(session);
        vm.AnnouncementGroup = vm.TargetGroups.First();
        vm.Text = "Secret text";
        await vm.PreviewCommand.ExecuteAsync(null);
        await vm.ConfirmCommand.ExecuteAsync(null);
        var entry = Assert.Single(vm.Notifications.Items);
        Assert.DoesNotContain(vm.Text, entry.AccessibleName);
        vm.Notifications.IsOpen = true;
        vm.Notifications.OpenCommand.Execute(entry);
        Assert.Equal(entry.OperationId, Assert.Single(vm.VisibleAnnouncements).Id);
        await vm.InspectCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(vm.Notifications.Items).Resolved);
        Assert.Equal(1, session.Writes);
        vm.Notifications.IsOpen = true;
        await vm.LogoutCommand.ExecuteAsync(null);
        Assert.Empty(vm.Notifications.Items);
        Assert.False(vm.Notifications.IsOpen);
        await vm.Attach(new FakeSession { Permissions = ["game.operations.read.own"] });
        Assert.Empty(vm.Notifications.Items);
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task BellIsKeyboardAccessibleAndDetailPreservesFilteredSelection()
    {
        var frame = HealthyFrame(14);
        var session = new ManagementSession { Frame = frame };
        var vm = new Workspace { EnvironmentName = "4Open • Test", JournalRoot = Directory.CreateTempSubdirectory().FullName };
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = 1380, Height = 850 };
        window.Show();
        var bell = window.FindControl<Button>("Bell")!;
        var panel = window.FindControl<NotificationFlyout>("Alerts")!;
        var alerts = vm.Notifications;
        void Activate(Button button)
        {
            window.UpdateLayout();
            Assert.True(button.Focus());
            Press(window, PhysicalKey.Enter);
        }
        Activate(bell);
        Assert.True(panel.IsEffectivelyVisible);
        Assert.False(window.FindControl<Border>("UnreadBadge")!.IsVisible);
        Assert.Empty(alerts.Items);
        Render(window, "bell-empty");
        Press(window, PhysicalKey.Escape);
        Assert.True(bell.IsFocused);
        session.Online = false;
        await vm.Tick();
        session.Online = true;
        var now = frame.ServerNow;
        session.Frame = frame with { ServerNow = now.AddSeconds(18) };
        await vm.Tick();
        alerts.ReadAllCommand.Execute(null);
        vm.Services.Selected = vm.Services.Rows.First();
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        Assert.True(vm.Reviewing);
        Assert.False(bell.IsEffectivelyEnabled);
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        await vm.Tick();
        vm.Page = 0;
        vm.Services.Selected = null;
        session.Frame = frame with { ServerNow = now.AddSeconds(20),
            Samples = frame.Samples.SetItem(202, frame.Samples[202] with { ReceivedAt = now.AddSeconds(-120) }) };
        await vm.Tick();
        session.Frame = Disconnect(session.Frame, 201);
        await vm.Tick();
        Activate(bell);
        Assert.True(panel.FindControl<Button>("DismissButton")!.IsFocused);
        Assert.Equal(3, alerts.Unread);
        Assert.Equal(2, alerts.Active);
        Assert.Equal(4, alerts.Total);
        foreach (var (w, h) in new[] { (1380, 850), (860, 650) })
        {
            window.Width = w;
            window.Height = h;
            Dispatcher.UIThread.RunJobs();
            Render(window, $"bell-{w}");
            var footer = panel.FindControl<Button>("MarkRead")!;
            Assert.InRange(footer.TranslatePoint(new Point(0, footer.Bounds.Height), window)!.Value.Y, 1, h);
        }
        Activate(panel.FindControl<Button>("UnreadOnly")!);
        Assert.Equal(3, alerts.Items.Length);
        Activate(panel.FindControl<Button>("ActiveOnly")!);
        Assert.Equal(2, alerts.Items.Length);
        Press(window, PhysicalKey.Escape);
        vm.Services.Query = "Sever";
        vm.Services.Grouping = "Podle skupiny";
        vm.Services.Selected = vm.Services.Rows.First();
        var before = vm.Services.Selected;
        Assert.DoesNotContain(vm.Services.Rows, r => r.Id == 201);
        Activate(bell);
        var entry = panel.GetVisualDescendants().OfType<Button>().Single(x =>
            x.CommandParameter is NotificationEntry { ServiceId: 201 });
        Activate(entry);
        Assert.False(alerts.IsOpen);
        Assert.Equal(2, alerts.Unread);
        await vm.Tick();
        Assert.Equal(201u, vm.Services.Selected!.Id);
        Press(window, PhysicalKey.Escape);
        Assert.Same(before, vm.Services.Selected);
        Assert.Equal("Sever", vm.Services.Query);
        Assert.Equal("Podle skupiny", vm.Services.Grouping);
        Activate(bell);
        Activate(panel.FindControl<Button>("MarkRead")!);
        Assert.Equal(0, alerts.Unread);
        Assert.Equal(2, alerts.Active);
        window.MouseDown(new Point(90, 60), MouseButton.Left);
        window.MouseUp(new Point(90, 60), MouseButton.Left);
        Assert.False(alerts.IsOpen);
        Assert.Equal(1, session.Submissions);
        window.Close();
    }

    [AvaloniaFact]
    public async Task LongNotificationListScrollsAndConnectionDetailSurvivesRecovery()
    {
        var frame = HealthyFrame(32);
        var rights = new List<string> { "services.read" };
        var session = new ManagementSession { Frame = frame, Permissions = rights };
        var vm = new Workspace();
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        session.Frame = frame with { Services = frame.Services.ToImmutableDictionary(x => x.Key,
            x => x.Value with { Name = new string('W', 160), LinkState = "Disconnected" }) };
        await vm.Tick();
        session.Online = false;
        await vm.Tick();
        var alerts = vm.Notifications;
        alerts.IsOpen = true;
        alerts.OpenCommand.Execute(alerts.Items.Single(x => x.Kind == NotificationKind.Connection));
        Assert.True(alerts.ShowingConnection);
        Dispatcher.UIThread.RunJobs();
        var panel = window.FindControl<NotificationFlyout>("Alerts")!;
        var scroll = panel.FindControl<ScrollViewer>("ListScroll")!;
        window.UpdateLayout();
        Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
        Assert.True(scroll.Viewport.Height > 100);
        var footer = panel.FindControl<Button>("MarkRead")!;
        Assert.InRange(footer.TranslatePoint(new Point(0, footer.Bounds.Height), window)!.Value.Y, 1, 650);
        session.Online = true;
        await vm.Tick();
        window.UpdateLayout();
        Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(), x =>
            x.IsEffectivelyVisible && x.Text == vm.Services.Message);
        rights.Clear();
        await vm.Tick();
        Assert.False(alerts.ShowingConnection);
        Assert.Empty(alerts.Items);
        window.Close();
    }
}
