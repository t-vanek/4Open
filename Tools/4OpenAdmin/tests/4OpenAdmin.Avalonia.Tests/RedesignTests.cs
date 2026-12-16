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
    [AvaloniaFact]
    public async Task ServiceReviewCancelsOnEscapeAndCannotOutliveWritePermission()
    {
        var rights = new List<string> { "services.read", "operations.read.own", "services.stop" };
        var session = new ManagementSession { Permissions = rights };
        var model = new Workspace { EnvironmentName = "4Open • Test" };
        await model.Attach(session);
        var window = new ModuleTestWindow(model) { Width = 860, Height = 650 };
        window.Show();
        model.Services.Selected = model.Services.Rows.First();
        await model.PreviewServiceCommand.ExecuteAsync("Stop");
        Dispatcher.UIThread.RunJobs();
        Render(window, "review-small");
        Assert.True(window.FindControl<Button>("CancelReview")!.IsFocused);
        Press(window, PhysicalKey.Escape);
        Assert.False(model.Reviewing);
        Assert.Equal(101u, model.Services.Selected!.Id);
        await model.PreviewServiceCommand.ExecuteAsync("Stop");
        rights.Remove("services.stop");
        await model.ConfirmServiceCommand.ExecuteAsync(null);
        Assert.False(model.Reviewing);
        Assert.Equal(0, session.Submissions);
        window.Close();
    }

    [AvaloniaFact]
    public async Task GroupChoicesAreIndependentAndAnnouncementChangesInvalidatePreview()
    {
        var vm = new Workspace();
        var session = new FakeSession();
        await vm.Attach(session);
        vm.ItemGroup = vm.TargetGroups.Last();
        vm.Text = "Přestávka";
        Assert.Contains("ř", vm.EncodingHint);
        vm.Text = "Restart";
        Assert.Empty(vm.EncodingHint);
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.False(vm.Ready);
        vm.AnnouncementGroup = vm.TargetGroups.First();
        await vm.PreviewCommand.ExecuteAsync(null);
        Assert.True(vm.Ready);
        Assert.Contains("Sever", vm.Recipients.Single());
        vm.ItemGroup = null;
        Assert.True(vm.Ready);
        vm.AnnouncementGroup = vm.TargetGroups.Last();
        Assert.False(vm.Ready);
        session.Frame = session.ReadMonitoring() with { Groups = session.ReadMonitoring().Groups.Remove(2) };
        await vm.Tick();
        Assert.Null(vm.AnnouncementGroup);
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task RepairAdviceRequiresFreshUnpersistedStateAndPermission()
    {
        var rights = new List<string> { "services.read", "operations.read.own", "services.restart-policy.write" };
        var session = new HistorySession { Permissions = rights };
        var plan = await session.PreviewServiceActionAsync(new(Guid.NewGuid(), 101, "Stop"), default);
        await session.ExecuteServiceActionAsync(new(Guid.NewGuid(), Guid.NewGuid(), plan.PlanId), default);
        var vm = new Workspace();
        await vm.Attach(session);
        vm.Services.Selected = vm.Services.Rows.Single(row => row.Id == 103);
        vm.ServiceHistoryCommand.Execute(null);
        var view = vm.Operations;
        await view.OpenCommand.ExecuteAsync(view.Rows[0]);
        Assert.Empty(view.RepairHint);
        Assert.DoesNotContain("Opravit", view.Detail!.Detail);
        Assert.Contains(view.Detail.Effects, e => e.Service == "Map 01" && e.Attention && e.Outcome.Contains("zápis selhal"));
        Assert.Contains(view.Detail.Effects, e => e.Service == "Relay 01" && e.Outcome.Contains("bez zaznamenaného kroku"));
        var saved = session.Frame!;
        session.Frame = saved with { Services = saved.Services.SetItem(103, saved.Services[103] with { RestartPersisted = false }) };
        await vm.Tick();
        Assert.Contains("Opravit", view.RepairHint);
        var managed = session.Frame;
        session.Frame = managed with { Services = managed.Services.SetItem(103, managed.Services[103] with
        {
            Binding = ServiceBinding.Local with { Actions = ServiceActions.Stop }
        }) };
        await vm.Tick();
        Assert.Empty(view.RepairHint);
        session.Frame = managed;
        session.AllowedServiceGroups = [2];
        await vm.Tick();
        Assert.Empty(view.RepairHint);
        session.AllowedServiceGroups = [1];
        await vm.Tick();
        Assert.Contains("Opravit", view.RepairHint);
        session.Online = false;
        await vm.Tick();
        Assert.Empty(view.RepairHint);
        session.Online = true;
        rights.Remove("services.restart-policy.write");
        await vm.Tick();
        Assert.Empty(view.RepairHint);
        session.Frame = saved;
        await vm.Tick();
        Assert.Contains("zápis selhal", view.Detail.Detail);
        view.StateIndex = 1;
        Assert.True(view.FiltersChanged);
        Assert.False(view.HasNext);
        await vm.Close();
    }

    [Fact]
    public void AuditSeparatesProcessingFromEffectsAndPreservesOriginalIdentifiers()
    {
        var operation = Guid.NewGuid();
        var item = new AuditRow(DateTimeOffset.UtcNow, Guid.NewGuid(), "ExecuteServiceAction", "Handled", Guid.NewGuid(), operation);
        Assert.Contains("Požadavek zpracován", item.Summary);
        Assert.DoesNotContain("Provedeno", item.Summary);
        Assert.Contains(operation.ToString(), item.Identifiers);
        Assert.Contains("ExecuteServiceAction", item.Identifiers);
        var effect = item with { Action = "Stop/101/", Outcome = "RestartNotPersisted" };
        Assert.Contains("Restart se neuložil", effect.Summary);
        Assert.Contains("#101", effect.Summary);
    }

    [AvaloniaFact]
    public async Task LiveDashboardSupportsGroupingSortingAndKeyboardSearch()
    {
        var session = new ManagementSession();
        var frame = session.Frame!;
        var services = frame.Services.Values.Concat(Enumerable.Range(3, 10).Select(i =>
            new Service((uint)(210 + i), 2, 3, (byte)i, 1, $"Map {i:00}", 4, "Connected")
            { ControlMode = "Managed", RestartEnabled = true, RestartPersisted = true, LinkGeneration = 3 }))
            .ToImmutableDictionary(s => s.Id);
        var samples = services.Values.Where(s => s.Id != 220).ToImmutableDictionary(s => s.Id, s =>
            new Sample(s.Id, frame.ServerNow.AddSeconds(s.Id == 202 ? -180 : -1), 0,
                s.Id == 102 ? 0u : (s.Id * 17) % 147, 0, 187, null, 5 + s.Id % 6, 0, null) { LinkGeneration = 3 });
        session.Frame = frame with { Services = services, Samples = samples,
            Machines = ImmutableDictionary<byte, string>.Empty.Add(1, "SRV-01") };
        var vm = new Workspace { EnvironmentName = "4Open • Test" };
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = 1440, Height = 900 };
        window.Show();
        var model = vm.Services;
        model.ShowUnverifiedCommand.Execute(null);
        Assert.Equal(220u, Assert.Single(model.Rows).Id);
        model.ShowAllCommand.Execute(null);
        model.Selected = model.Rows.Single(s => s.Id == 202);
        model.SortCommand.Execute(ServiceColumn.Players);
        model.SortCommand.Execute(ServiceColumn.Players);
        model.Grouping = "Podle skupiny";
        Render(window, "dashboard");
        model.SortCommand.Execute(ServiceColumn.Status);
        model.Grouping = model.Groupings.First();
        Render(window, "dashboard-status");
        foreach (var scale in new[] { 1.0, 1.25, 1.5 })
        {
            window.Width = 1440 / scale;
            window.Height = Math.Max(650, 900 / scale);
            // SizeChanged updates the rail and header heights. Commit that layout before hit-testing.
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            using var resized = window.CaptureRenderedFrame();
            Assert.False(vm.PanelOpen || vm.ProgressOpen);
            var pane = window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "DetailPanel");
            Assert.True(pane.IsEffectivelyVisible);
            ClickDomain(window, "ManageService");
            var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ReconnectService");
            Assert.True(button.IsEffectivelyVisible);
            var bottom = button.TranslatePoint(new Avalonia.Point(0, button.Bounds.Height), window);
            Assert.InRange(bottom!.Value.Y, 0, window.Bounds.Height);
            ClickDomain(window, "ClosePanel");
        }
        window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
        window.KeyReleaseQwerty(PhysicalKey.F, RawInputModifiers.Control);
        Dispatcher.UIThread.RunJobs();
        Assert.True(window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "Search").IsFocused);
        window.Close();
    }
}
