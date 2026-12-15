using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FourOpen.Admin.Client;
using Xunit;
using Sample = FourOpen.Control.Contracts.V2.ServiceSample;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    private static MonitoringFrame OrderedExample()
    {
        var source = new FakeSession().ReadMonitoring();
        var now = source.ServerNow;
        var services = source.Services.Values.Select(s => s with
        {
            StatusCode = 4, ControlMode = "Managed", LinkGeneration = 7,
            Name = s.Id switch { 102 => "Map 10", 103 => "Map 2", _ => s.Name }
        }).ToImmutableDictionary(s => s.Id);
        Sample Measure(uint id, int age, uint users, uint ping) =>
            new(id, now.AddSeconds(-age), 1, users, 1, 154, now, ping, 1, now) { LinkGeneration = 7 };
        Sample[] samples = [Measure(101, 2, 100, 9), Measure(102, 10, 0, 100), Measure(103, 1, 8, 9),
            Measure(202, 180, 777, 1)];
        return source with { Services = services, Samples = samples.ToImmutableDictionary(s => s.ServiceId) };
    }

    [Fact]
    public void SortUsesTypedValuesAndStableTiesWithMissingMetricsLast()
    {
        var model = new ServicesViewModel();
        var frame = OrderedExample();
        model.Update(frame);
        void Check(ServiceColumn column, params uint[] ids)
        {
            model.SortCommand.Execute(column);
            Assert.Equal(ids, model.Rows.Select(r => r.Id));
        }
        Check(ServiceColumn.Players, 102, 103, 101, 201, 202);
        Check(ServiceColumn.Players, 101, 103, 102, 201, 202);
        Check(ServiceColumn.Players, 101, 102, 103, 201, 202);
        Assert.Equal(ServiceColumn.Default, model.Order.Column);
        Check(ServiceColumn.Ping, 101, 103, 102, 201, 202);
        Check(ServiceColumn.Ping, 102, 101, 103, 201, 202);
        Check(ServiceColumn.Reply, 103, 101, 102, 202, 201);
        Check(ServiceColumn.Reply, 202, 102, 101, 103, 201);
        Check(ServiceColumn.Status, 201, 202, 101, 102, 103);
        Check(ServiceColumn.Name, 103, 202, 102, 101, 201);
        Check(ServiceColumn.Group, 101, 102, 103, 201, 202);
        Check(ServiceColumn.Group, 201, 202, 101, 102, 103);
        model.Update(frame with { Source = MonitoringSource.Offline });
        Check(ServiceColumn.Ping, 101, 102, 103, 201, 202);
        Assert.All(model.Rows, r => Assert.Equal("—", r.Ping));
    }

    [Fact]
    public void SectionsRespectVisibleCountsFiltersAndUpdatedMeasurements()
    {
        var model = new ServicesViewModel();
        var frame = OrderedExample();
        model.Update(frame);
        model.Grouping = "Podle skupiny";
        model.SortCommand.Execute(ServiceColumn.Players);
        model.Selected = model.Rows.First();
        var selected = model.Selected;
        Assert.Equal("1 · Sever   ·   3", selected.Section);
        model.Query = "Map";
        Assert.Equal("1 · Sever   ·   2", model.Rows[0].Section);
        Assert.Null(model.Rows[1].Section);
        Assert.Equal("2 · Jih   ·   1", model.Rows[2].Section);
        model.ResetCommand.Execute(null);
        model.Update(frame with { Samples = frame.Samples.SetItem(102, frame.Samples[102] with { Users = 123 }) });
        Assert.Same(selected, model.Rows[2]);
        Assert.Same(selected, model.Selected);
        Assert.Null(selected.Section);
        Assert.Equal("123", model.Detail!.Players);
        model.Grouping = "Podle typu";
        Assert.Equal(3, model.Rows.Count(r => r.Section != null));
        model.Grouping = "Podle stavu";
        model.OnlyProblems = true;
        Assert.Null(model.Selected);
        Assert.Equal(new[] { "Odpojeno   ·   1", "Bez odezvy   ·   1" }, model.Rows.Select(r => r.Section));
        model.Clear();
        Assert.Equal("Bez seskupení", model.Grouping);
        Assert.Equal(ServiceColumn.Default, model.Order.Column);
    }

    [AvaloniaFact]
    public async Task MovingAReviewedWorldPreservesThePlanUntilTheTargetIsFilteredOut()
    {
        var session = new ManagementSession();
        var vm = new Workspace();
        await vm.Attach(session);
        var window = new MainWindow(vm);
        window.Show();
        var model = vm.Services;
        model.Selected = model.Rows.First();
        model.SortCommand.Execute(ServiceColumn.Name);
        Assert.Equal(101u, model.Selected!.Id);
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        Assert.True(vm.Reviewing);
        model.ResetOrderCommand.Execute(null);
        window.UpdateLayout();
        Assert.Same(model.Selected, model.Rows[0]);
        Assert.True(vm.Reviewing);
        model.Query = "Map";
        Assert.Null(model.Selected);
        Assert.False(vm.Reviewing);
        Assert.Equal(0, session.Submissions);
        window.Close();
    }

    [AvaloniaFact]
    public async Task WorldReviewSurvivesFreshPlayerOrderingButExpiresWhenMapRestartChanges()
    {
        var frame = HealthyFrame();
        var session = new ManagementSession { Frame = frame };
        var vm = new Workspace();
        await vm.Attach(session);
        var window = new MainWindow(vm) { Width = 1200, Height = 800 };
        window.Show();
        var view = vm.Services;
        var world = view.Selected = view.Rows.Single(r => r.Id == 101);
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        Assert.True(vm.Reviewing);
        var rows = vm.ReviewRows;
        view.SortCommand.Execute(ServiceColumn.Players);
        var position = view.Rows.IndexOf(world);
        var now = frame.ServerNow.AddSeconds(1);
        session.Frame = frame with
        {
            CapturedAt = now, ServerNow = now,
            Samples = frame.Samples.SetItem(101, frame.Samples[101] with { Users = 150, ReceivedAt = now })
        };
        await vm.Tick();
        Render(window, "review-reordered");
        Assert.True(view.Rows.IndexOf(world) > position);
        Assert.Equal("150", world.Players);
        Assert.Same(world, view.Selected);
        Assert.True(vm.Reviewing);
        Assert.Same(rows, vm.ReviewRows);
        Assert.Contains("World 01", Assert.Single(rows, r => r.Stopping).Service);

        session.Frame = session.Frame with
        {
            Services = frame.Services.SetItem(103, frame.Services[103] with { RestartEnabled = false })
        };
        await vm.Tick();
        Assert.Same(world, view.Selected);
        Assert.False(vm.Reviewing);
        Assert.Empty(vm.ReviewRows);
        Assert.Contains("nový náhled", vm.Message);
        Render(window, "review-invalidated");
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        Assert.Equal(0, session.Submissions);
        window.Close();
    }

    [AvaloniaFact]
    public async Task KeyboardOpensDetailAndReturnsToTheSameServiceAfterReordering()
    {
        var vm = new Workspace();
        await vm.Attach(new FakeSession { Frame = OrderedExample() });
        var window = new MainWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "ServiceList");
        var close = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "BackToList");
        foreach (var (width, height) in new[] { (860, 650), (1200, 800) })
        {
            window.Width = width;
            window.Height = height;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var world = vm.Services.Rows.Single(row => row.Id == 101);
            Assert.True(list.ContainerFromItem(world)!.Focus());
            Press(window, PhysicalKey.Enter);
            Assert.Same(world, vm.Services.Selected);
            Assert.True(close.IsFocused);
            Render(window, $"keyboard-detail-{width}");
            Press(window, PhysicalKey.Escape);
            Assert.True(list.ContainerFromItem(world)!.IsFocused);
            // Sorting can recycle the focused virtualized row after the panel closes.
            vm.Services.SortCommand.Execute(ServiceColumn.Players);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Null(list.SelectedItem);
            Render(window, $"keyboard-list-{width}");
            Assert.True(list.ContainerFromItem(world)!.IsFocused);
        }
        window.Close();
    }

    [AvaloniaFact]
    public async Task HeaderClickMovesTheSelectedServiceWithoutChangingTheTarget()
    {
        var vm = new Workspace();
        var window = new MainWindow(vm) { Width = 1440, Height = 900 };
        window.Show();
        var session = new FakeSession { Frame = OrderedExample() };
        await vm.Attach(session);
        window.UpdateLayout();
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "ServiceList");
        var selected = vm.Services.Rows[1];
        list.SelectedItem = selected;
        var selectionChanges = 0;
        vm.Services.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ServicesViewModel.Selected)) selectionChanges++;
        };
        var header = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "SortPlayers");
        void Click()
        {
            window.UpdateLayout();
            var point = header.TranslatePoint(new Point(18, 18), window)!.Value;
            window.MouseMove(point, RawInputModifiers.None);
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Same(selected, vm.Services.Selected);
            Assert.Same(selected, list.SelectedItem);
        }
        Click();
        Assert.Equal("Hráči ↑", header.Content);
        Assert.Equal(0, list.SelectedIndex);
        Click();
        Assert.Equal(2, list.SelectedIndex);
        var group = window.GetVisualDescendants().OfType<ComboBox>().Single(x => x.Name == "GroupingBox");
        group.SelectedIndex = 1;
        Assert.Equal("Podle skupiny", vm.Services.Grouping);
        await vm.Tick();
        Assert.Same(selected, list.SelectedItem);
        Render(window, "services-sorted");
        vm.Services.SortCommand.Execute(ServiceColumn.Process);
        window.Width = 860;
        window.Height = 650;
        Render(window, "services-sorted-small");
        Assert.False(list.IsEffectivelyVisible);
        Assert.Equal(0, selectionChanges);
        Press(window, PhysicalKey.Escape);
        Assert.True(header.IsEffectivelyVisible);
        Assert.True(list.IsEffectivelyVisible);
        var reset = window.GetVisualDescendants().OfType<Button>().Single(x => x.Classes.Contains("hiddenSort"));
        Assert.True(reset.IsEffectivelyVisible);
        reset.Command!.Execute(null);
        Assert.Equal(ServiceColumn.Default, vm.Services.Order.Column);
        Assert.Null(list.SelectedItem);
        window.Close();
    }
}
