using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace FourOpen.Admin.Desktop;

public sealed partial class ServicesView : UserControl
{
    public ServicesView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => LayoutDetail();
        DetailPanel.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) LayoutDetail();
        };
        DataContextChanged += (_, _) => LayoutDetail();
        Overview.SizeChanged += (_, e) =>
        {
            Classes.Set("compact", e.NewSize.Width < 842);
            Search.MaxWidth = 340;
            GroupText.IsVisible = e.NewSize.Width >= 748;
        };
        BackToList.Click += (_, _) => Back();
        ServiceList.ContainerClearing += (_, e) =>
        {
            if (e.Container is not { IsFocused: true, DataContext: ServiceRowViewModel row }) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (ServiceList.IsEffectivelyVisible && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() == null)
                    ServiceList.ContainerFromItem(row)?.Focus();
            }, DispatcherPriority.Loaded);
        };
        ServiceList.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None ||
                e.Source is not ListBoxItem { DataContext: ServiceRowViewModel row }) return;
            if (DataContext is not Workspace vm) return;
            vm.Services.InspectRowCommand.Execute(row.Id);
            e.Handled = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (ServiceList.SelectedItem == row && BackToList.IsEffectivelyVisible)
                    BackToList.Focus(NavigationMethod.Tab);
            }, DispatcherPriority.Loaded);
        }, RoutingStrategies.Tunnel);
    }

    private void ToggleGrouping(object? sender, RoutedEventArgs args)
    {
        FilterButton.IsChecked = true;
        Dispatcher.UIThread.Post(() => { GroupingBox.Focus(); GroupingBox.IsDropDownOpen = true; });
    }

    internal void LayoutDetail()
    {
        bool narrow = Bounds.Width < 1060;
        bool low = Bounds.Height < 676;
        Classes.Set("narrow", narrow);
        Overview.IsVisible = !DetailPanel.IsVisible;
        WideRail.IsVisible = DetailPanel.IsVisible && !narrow;
        ServiceHero.Height = low ? 120 : 156;
        ActionBar.Height = low ? 54 : 62;
        Facts.Spacing = low ? 9 : 15;
        OverviewChart.Height = low ? 64 : 100;
    }

    internal void FocusManage() => (ManageService.IsEffectivelyVisible ? ManageService : BackToList).Focus();

    private ScrollViewer? ActiveScroll => DetailPanel.IsVisible
        ? DetailPanel.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault(c => c.IsVisible)
        : DataContext is Workspace { Services.Topology: true } ? GraphScroll
        : ServiceList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    internal Vector ScrollOffset
    {
        get => ActiveScroll?.Offset ?? default;
        set { if (ActiveScroll is { } view) view.Offset = value; }
    }

    private void Back()
    {
        if (DataContext is not Workspace vm) return;
        var selected = vm.Services.Selected;
        if (vm.CanGoBack) vm.Traverse(false);
        else vm.Services.CloseDetailCommand.Execute(null);
        if (vm.Page == 0 && vm.Services.Selected == null) ReturnToList(selected);
    }

    private void ReturnToList(ServiceRowViewModel? row)
    {
        Dispatcher.UIThread.Post(() =>
        {
            // A telemetry update can reorder the rows before the list is visible again.
            var index = row == null ? -1 : ServiceList.Items.IndexOf(row);
            if (index >= 0)
            {
                ServiceList.ScrollIntoView(index);
                ServiceList.UpdateLayout();
                ServiceList.ContainerFromIndex(index)?.Focus();
            }
            else ServiceList.Focus();
        }, DispatcherPriority.Loaded);
    }

    internal void FindService()
    {
        if (DataContext is Workspace vm && vm.Services.Selected != null) vm.Services.LeaveDetail();
        Dispatcher.UIThread.Post(() => { Search.Focus(); Search.SelectAll(); });
    }

    internal void Escape()
    {
        if (DataContext is Workspace { Services.Selected: not null }) Back();
        else if (!string.IsNullOrEmpty(Search.Text)) Search.Clear();
        else FilterButton.IsChecked = false;
    }
}
