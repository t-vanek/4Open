using Avalonia.Controls;
using Avalonia.Input;

namespace FourOpen.Admin.Desktop;

public sealed partial class NotificationFlyout : UserControl
{
    public NotificationFlyout() => InitializeComponent();

    internal void FocusClose() => DismissButton.Focus();
    internal void ScrollToFirst() => ListScroll.ScrollToHome();

    private void Dismiss(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is NotificationCenterViewModel vm) vm.IsOpen = false;
        e.Handled = true;
    }
}
