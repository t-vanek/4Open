using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace FourOpen.Admin.Desktop;

public sealed partial class ConsoleView : UserControl
{
    private int _copyRevision;
    private bool _following;

    public ConsoleView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => FocusPrompt();
        AddHandler(KeyDownEvent, TerminalKey, RoutingStrategies.Tunnel);
        CommandLine.AddHandler(KeyDownEvent, InputKey, RoutingStrategies.Tunnel);
        ConsoleSearch.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            FocusPrompt();
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        LogEvents.PropertyChanged += (_, e) =>
        {
            if (e.Property == ItemsControl.ItemCountProperty || e.Property == ItemsControl.ItemsSourceProperty) Follow();
        };
        DataContextChanged += (_, _) => CloseOptions();
        PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty) return;
            if (IsVisible) { Follow(); FocusPrompt(); }
            else { CloseOptions(); SearchBar.IsVisible = QuickHelp.IsVisible = false; }
        };
        LogEvents.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            if (e.Delta.Y > 0) Hold();
        }, RoutingStrategies.Tunnel);
        LogEvents.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control)
            {
                CopyOutputText(this, e);
                e.Handled = true;
            }
            if (e.Key is Key.PageUp or Key.Up or Key.Home || e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control)
                Hold();
        }, RoutingStrategies.Tunnel);
        LogEvents.AddHandler(PointerPressedEvent, (_, _) => Hold(), RoutingStrategies.Tunnel);
        LogEvents.SelectionChanged += (_, _) =>
        {
            if (LogEvents.SelectedItem != null) Hold();
        };
    }

    private void FocusPrompt() => Dispatcher.UIThread.Post(() =>
    {
        if (IsEffectivelyVisible && DataContext is Workspace { Page: Workspace.TerminalPage, TerminalAvailable: true })
        {
            CommandLine.Focus();
            CommandLine.CaretIndex = CommandLine.Text?.Length ?? 0;
        }
    }, DispatcherPriority.Loaded);

    private async void TerminalKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.L && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            await RunInput("clear", preserveInput: true);
        }
    }

    private async void InputKey(object? sender, KeyEventArgs e)
    {
        if (DataContext is not Workspace model) return;
        if (e.Key == Key.R && e.KeyModifiers == KeyModifiers.Control)
        {
            model.Output.SearchHistory();
            FocusPrompt();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.Shift)
        {
            model.CompleteTerminal(-1);
            FocusPrompt();
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers != KeyModifiers.None) return;
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                await RunInput(CommandLine.Text ?? "");
                return;
            case Key.Tab:
                CompleteInput(sender, e);
                break;
            case Key.Up:
            case Key.Down:
                model.Output.Recall(e.Key == Key.Up ? -1 : 1);
                FocusPrompt();
                break;
            default: return;
        }
        e.Handled = true;
    }

    private async Task RunInput(string command, bool preserveInput = false)
    {
        if (DataContext is not Workspace model || model.Busy || string.IsNullOrWhiteSpace(command)) return;
        CloseOptions();
        SearchBar.IsVisible = QuickHelp.IsVisible = false;
        var draft = preserveInput ? model.Output.Input : null;
        await model.ExecuteTerminal(command);
        if (draft != null) model.Output.Input = draft;
        Follow();
        FocusPrompt();
    }

    private void CompleteInput(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not Workspace model) return;
        model.CompleteTerminal();
        FocusPrompt();
    }

    private void Help(object? sender, RoutedEventArgs e) => ShowHelp();

    internal void ShowHelp()
    {
        CloseOptions();
        if (DataContext is Workspace model) model.RefreshQuickHelp();
        QuickHelp.IsVisible = true;
        FocusPrompt();
    }

    private void Dismiss(object? sender, RoutedEventArgs e) => DismissOverlay();

    private void PauseOrResume(object? sender, RoutedEventArgs e) => TogglePause();

    internal void TogglePause()
    {
        if (DataContext is not Workspace { Output.Confirming: false } model) return;
        model.Output.TogglePauseCommand.Execute(null);
        if (!model.Output.Paused) Follow();
        if (!SearchBar.IsVisible) FocusPrompt();
    }

    private void ClearFilter(object? sender, RoutedEventArgs e)
    {
        if (DataContext is Workspace model) model.Output.ResetFilter();
        FocusPrompt();
    }

    private void Warnings(object? sender, RoutedEventArgs e)
    {
        if (DataContext is Workspace model) model.Output.ProblemsOnly = !model.Output.ProblemsOnly;
        FocusPrompt();
    }

    private void ShowSearch(object? sender, RoutedEventArgs e) => Find();

    private void HideSearch()
    {
        if (DataContext is Workspace model) model.Output.Search = "";
        SearchBar.IsVisible = false;
        FocusPrompt();
    }

    private void Hold()
    {
        if (DataContext is Workspace { Output.Paused: false, Output.Confirming: false } model)
            model.Output.TogglePauseCommand.Execute(null);
    }

    private void Follow()
    {
        if (_following) return;
        _following = true;
        Dispatcher.UIThread.Post(() =>
        {
            _following = false;
            if (!IsEffectivelyVisible || DataContext is not Workspace { Output.Paused: false }) return;
            if (LogEvents.ItemCount > 0) LogEvents.ScrollIntoView(LogEvents.ItemCount - 1);
        }, DispatcherPriority.Loaded);
    }

    private void ClearSelection(object? sender, RoutedEventArgs e) => LogEvents.SelectedItems?.Clear();

    private void FilterOperation(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not Workspace model || model.Output.SelectedEvent?.OperationId is not { } id) return;
        model.Output.ResetFilter();
        model.Output.Search = id.ToString();
        SearchBar.IsVisible = true;
    }

    internal bool DismissOverlay()
    {
        if (ClearReview.IsVisible || OutputOptions.IsVisible)
        {
            CloseOptions();
            if (SearchBar.IsVisible) MoreOutput.Focus();
            else FocusPrompt();
        }
        else if (QuickHelp.IsVisible) { QuickHelp.IsVisible = false; FocusPrompt(); }
        else if (DataContext is Workspace { Output.Monitoring: true } monitor)
        {
            monitor.Output.CloseMonitor();
            if (monitor.Output.Paused) TogglePause();
            Follow();
            FocusPrompt();
        }
        else if (LogEvents.SelectedItem != null) { LogEvents.SelectedItems?.Clear(); FocusPrompt(); }
        else if (SearchBar.IsVisible) HideSearch();
        else if (DataContext is Workspace { TerminalCode: not null } active)
        {
            active.CloseServicePanel();
            if (active.Output.Input.TrimStart().StartsWith("confirm ", StringComparison.OrdinalIgnoreCase))
                active.Output.Input = "";
            active.Output.Answer("Preview cancelled. No action sent.", "CANCEL");
            FocusPrompt();
        }
        else if (DataContext is Workspace history && history.Output.DismissCompletion()) FocusPrompt();
        else if (DataContext is Workspace w && (w.Output.Completion != "" || w.Output.Input != ""))
        {
            w.Output.Completion = w.Output.Input = "";
            FocusPrompt();
        }
        else if (DataContext is Workspace { Output.HasFilter: true } filtered) filtered.Output.ResetFilter();
        else return false;
        return true;
    }

    private void ToggleOptions(object? sender, RoutedEventArgs e) => ToggleOutputOptions();

    internal void ToggleOutputOptions()
    {
        if (DataContext is Workspace model) model.Output.CloseMonitor();
        QuickHelp.IsVisible = false;
        if (OutputOptions.IsVisible || ClearReview.IsVisible)
        {
            DismissOverlay();
            return;
        }
        OutputOptions.IsVisible = true;
        if (CopyOutput.IsEnabled) CopyOutput.Focus();
        else if (ClearOutput.IsEnabled) ClearOutput.Focus();
        else FooterClose.Focus();
    }

    private void AskClear(object? sender, RoutedEventArgs e)
    {
        OutputOptions.IsVisible = false;
        ClearReview.IsVisible = true;
        CancelClear.Focus();
    }

    private void CloseOptions(object? sender = null, RoutedEventArgs? e = null) =>
        OutputOptions.IsVisible = ClearReview.IsVisible = false;

    private void ClearSession(object? sender, RoutedEventArgs e)
    {
        CloseOptions();
        if (DataContext is Workspace model)
        {
            if (model.TerminalCode != null) model.CloseServicePanel();
            model.Output.ClearCommand.Execute(null);
            SearchBar.IsVisible = false;
            FocusPrompt();
        }
    }

    private async void ExportText(object? sender, RoutedEventArgs e) => await Export(false);
    private async void ExportJson(object? sender, RoutedEventArgs e) => await Export(true);

    private async Task Export(bool json)
    {
        CloseOptions();
        if (DataContext is not Workspace model || !model.Output.HasEvents ||
            TopLevel.GetTopLevel(this) is not { } window) return;
        var revision = model.Output.SessionRevision;
        var contents = model.Output.Export(json);
        var extension = json ? "json" : "txt";
        try
        {
            using var file = await window.StorageProvider.SaveFilePickerAsync(new()
            {
                Title = "Uložit zobrazené události", DefaultExtension = extension,
                SuggestedFileName = $"4OpenAdmin-{DateTime.Now:yyyyMMdd-HHmmss}.{extension}"
            });
            if (file == null || DataContext != model || revision != model.Output.SessionRevision) return;
            await using (var stream = await file.OpenWriteAsync())
            {
                if (revision != model.Output.SessionRevision) return;
                if (stream.CanSeek) stream.SetLength(0);
                await using var writer = new StreamWriter(stream);
                await writer.WriteAsync(contents);
            }
            Notify("Výpis uložen");
        }
        catch (Exception) { Notify("Export se nezdařil"); }
    }

    internal void Find()
    {
        if (DataContext is Workspace model) model.Output.CloseMonitor();
        CloseOptions();
        QuickHelp.IsVisible = false;
        SearchBar.IsVisible = true;
        ConsoleSearch.Focus();
        ConsoleSearch.SelectAll();
    }

    private async void CopyOutputText(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not Workspace model || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        var selected = EventMessage.SelectedText;
        if (string.IsNullOrEmpty(selected)) selected = EventInfo.SelectedText;
        if (string.IsNullOrEmpty(selected) && LogEvents.SelectedItems is { Count: > 0 } items)
            selected = OperationsConsole.Format(items.OfType<ConsoleEvent>().OrderBy(x => x.Sequence));
        var text = string.IsNullOrEmpty(selected) ? model.Output.Text : selected;
        if (text.Length == 0) return;
        try
        {
            await clipboard.SetTextAsync(text);
            Notify(string.IsNullOrEmpty(selected) ? "Výpis zkopírován" : "Výběr zkopírován");
        }
        catch (Exception) { Notify("Schránka není dostupná"); }
    }

    private async void Notify(string message)
    {
        var revision = ++_copyRevision;
        CopyStatus.Text = message;
        CopyStatus.IsVisible = true;
        await Task.Delay(1800);
        if (revision == _copyRevision) CopyStatus.IsVisible = false;
    }
}
