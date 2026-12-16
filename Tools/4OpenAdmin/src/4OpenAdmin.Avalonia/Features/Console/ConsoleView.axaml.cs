using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace FourOpen.Admin.Desktop;

public sealed partial class ConsoleView : UserControl
{
    private int _copyRevision;

    public ConsoleView()
    {
        InitializeComponent();
        LogText.TextChanged += (_, _) => Follow();
        ResumeOutput.Click += (_, _) => Follow();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && IsVisible) Follow();
        };
        LogText.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            if (e.Delta.Y > 0) Hold();
        }, RoutingStrategies.Tunnel);
        LogText.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.PageUp or Key.Up or Key.Home || e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control)
                Hold();
        }, RoutingStrategies.Tunnel);
        LogText.AddHandler(PointerPressedEvent, (_, _) =>
        {
            if (LogText.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } view &&
                view.Extent.Height > view.Viewport.Height) Hold();
        }, RoutingStrategies.Tunnel);
    }

    private void Hold()
    {
        if (DataContext is Workspace { Output.Paused: false } model)
            model.Output.TogglePauseCommand.Execute(null);
    }

    private void Follow() => Dispatcher.UIThread.Post(() =>
    {
        if (!IsEffectivelyVisible || DataContext is not Workspace { Output.Paused: false }) return;
        LogText.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()?.ScrollToEnd();
    }, DispatcherPriority.Loaded);

    internal void FocusActions()
    {
        if (ConsoleManage.IsEffectivelyVisible && ConsoleManage.IsEffectivelyEnabled) ConsoleManage.Focus();
        else if (ConsoleDetail.IsEffectivelyVisible) ConsoleDetail.Focus();
        else ConsoleAll.Focus();
    }

    internal void Find()
    {
        ConsoleSearch.Focus();
        ConsoleSearch.SelectAll();
    }

    private async void CopyOutputText(object? sender, RoutedEventArgs args)
    {
        var revision = ++_copyRevision;
        var selected = LogText.SelectedText;
        var text = string.IsNullOrEmpty(selected) ? LogText.Text : selected;
        if (string.IsNullOrEmpty(text) || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try
        {
            await clipboard.SetTextAsync(text);
            CopyStatus.Text = string.IsNullOrEmpty(selected) ? "Výpis zkopírován" : "Výběr zkopírován";
        }
        catch (Exception) { CopyStatus.Text = "Schránka není dostupná"; }
        CopyStatus.IsVisible = true;
        await Task.Delay(1800);
        if (revision == _copyRevision) CopyStatus.IsVisible = false;
    }
}
