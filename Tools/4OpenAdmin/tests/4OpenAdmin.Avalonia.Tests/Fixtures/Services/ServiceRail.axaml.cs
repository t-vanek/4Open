using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Interactivity;

namespace FourOpen.Admin.Desktop;

public sealed partial class ServiceRail : UserControl
{
    public static readonly StyledProperty<ServiceRowViewModel?> CurrentProperty =
        AvaloniaProperty.Register<ServiceRail, ServiceRowViewModel?>(nameof(Current));
    public ServiceRowViewModel? Current { get => GetValue(CurrentProperty); set => SetValue(CurrentProperty, value); }

    public ServiceRail()
    {
        InitializeComponent();
        PropertyChanged += (_, e) =>
        {
            if (e.Property != CurrentProperty && e.Property != IsVisibleProperty) return;
            if (IsVisible && Current != null)
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsEffectivelyVisible && Current is { } row && RailItems.Items.Contains(row))
                        RailItems.ScrollIntoView(row);
                }, DispatcherPriority.Loaded);
        };
    }

    internal void FocusClose() => CloseRail.Focus();

    private void SelectAll(object? sender, RoutedEventArgs args)
    {
        if (DataContext is Workspace workspace) workspace.Services.NeedsAttentionOnly = false;
    }

    private void SelectProblems(object? sender, RoutedEventArgs args)
    {
        if (DataContext is Workspace workspace) workspace.Services.NeedsAttentionOnly = true;
    }
}
