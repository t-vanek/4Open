using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace FourOpen.Admin.Desktop;

public sealed partial class ServicesView : UserControl
{
    public ServicesView()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < 980;
            Classes.Set("narrow", narrow);
            Overview.IsVisible = !narrow || !DetailPanel.IsVisible;
            Grid.SetColumn(LastMeasurement, narrow ? 1 : 0);
            Grid.SetRow(LastMeasurement, narrow ? 0 : 1);
            Facts.ColumnDefinitions[1].Width = narrow ? GridLength.Star : new GridLength(0);
            LastMeasurement.Margin = narrow ? new Thickness(18,0,0,0) : new Thickness(0,14,0,0);
            Grid.SetColumn(DetailPanel, narrow ? 0 : 1);
            DetailPanel.Width = narrow ? double.NaN : Math.Clamp(e.NewSize.Width * 0.36, 420, 470);
            DetailPanel.Margin = new Thickness(narrow ? 0 : 16, 0, 0, 0);
        };
        DetailPanel.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty)
                Overview.IsVisible = !Classes.Contains("narrow") || !DetailPanel.IsVisible;
        };
        Overview.SizeChanged += (_, e) =>
        {
            Classes.Set("compact", e.NewSize.Width < 842);
            Search.MaxWidth = 340;
            GroupText.IsVisible = e.NewSize.Width >= 748;
        };
        BackToList.Click += (_, _) => ReturnToList();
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

    private void ReturnToList()
    {
        var row = ServiceList.SelectedItem;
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
        if (DataContext is Workspace vm && vm.Services.Inspecting) vm.Services.CloseDetailCommand.Execute(null);
        if (Classes.Contains("narrow")) ServiceList.SelectedItem = null;
        Dispatcher.UIThread.Post(() => { Search.Focus(); Search.SelectAll(); });
    }

    internal void Escape()
    {
        if (More.IsChecked == true) More.IsChecked = false;
        else if (DataContext is Workspace vm && vm.Services.Inspecting) vm.Services.CloseDetailCommand.Execute(null);
        else if (ServiceList.SelectedItem != null)
        {
            ReturnToList();
            ServiceList.SelectedItem = null;
        }
        else if (!string.IsNullOrEmpty(Search.Text)) Search.Clear();
        else FilterButton.IsChecked = false;
    }
}
