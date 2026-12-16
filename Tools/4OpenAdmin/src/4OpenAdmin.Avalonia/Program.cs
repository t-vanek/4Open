using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.Input;

namespace FourOpen.Admin.Desktop;

public sealed class App : Application
{
    [STAThread]
    public static void Main(string[] args) =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().StartWithClassicDesktopLifetime(args);

    public override void Initialize()
    {
        var theme = new FluentTheme();
        theme.Palettes[Avalonia.Styling.ThemeVariant.Dark] = new ColorPaletteResources
            { Accent = Avalonia.Media.Color.Parse("#E9B558") };
        Styles.Add(theme);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new AuthenticationCoordinator(window => desktop.MainWindow = window).CreateLogin();
        base.OnFrameworkInitializationCompleted();
    }
}

public sealed partial class MainWindow : Window
{
    public MainWindow() : this(new Workspace()) { }

    private void ToggleNotifications(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is Workspace { SignedIn: true, PanelOpen: false } model)
            model.Notifications.IsOpen = !model.Notifications.IsOpen;
    }

    private void DismissPanel(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is Workspace vm) vm.CloseServicePanel();
        e.Handled = true;
    }

    internal MainWindow(Workspace model)
    {
        InitializeComponent();
        Control[] pages = [ServicesView, ItemsView, AnnouncementView, HistoryView, LinkView, SecurityView, AgentsView, Realm, ConsolePage];
        void ShowPage()
        {
            for (int i = 0; i < pages.Length; i++) pages[i].IsVisible = model.Page == i;
            ModuleMessage.IsVisible = model.Page is > 0 and < 7;
        }
        ShowPage();
        DataContext = model;
        model.CaptureScroll = () => model.Page == 7 ? Realm.ScrollOffset : model.Page == 0 ? Monitor.ScrollOffset : default;
        model.RestoreScroll = offset =>
        {
            var page = model.Page;
            Dispatcher.UIThread.Post(() =>
            {
                if (page != model.Page) return;
                if (page == 7) Realm.ScrollOffset = offset;
                if (page == 0) Monitor.ScrollOffset = offset;
            }, DispatcherPriority.Loaded);
        };
        model.Services.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ServicesViewModel.Selected)) NavigationBar.Refresh();
            if (e.PropertyName == nameof(ServicesViewModel.ListSelection)) Monitor.LayoutDetail();
        };
        SizeChanged += (_, e) =>
        {
            Classes.Set("short", e.NewSize.Height < 721);
        };
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Workspace.Page)) ShowPage();
            if (e.PropertyName is nameof(Workspace.Live) or nameof(Workspace.ServiceUnavailable)) NavigationBar.Refresh();
            if (e.PropertyName == nameof(Workspace.ProgressOpen) && model.ProgressOpen)
                Dispatcher.UIThread.Post(() =>
                {
                    if (!model.ProgressOpen) return;
                    ProgressScroll.ScrollToHome();
                    HideProgressButton.Focus();
                }, DispatcherPriority.Loaded);
            if (e.PropertyName is nameof(Workspace.PanelOpen) or nameof(Workspace.ShowingReview))
                Dispatcher.UIThread.Post(() =>
                {
                    if (model.ShowingReview)
                    {
                        ReviewScroll.ScrollToHome();
                        CancelReview.Focus();
                    }
                    else if (model.ManagingService)
                    {
                        ActionsScroll.ScrollToHome();
                        ClosePanel.Focus();
                    }
                    else if (model.ChoosingService) SmallRail.FocusClose();
                    else if (!model.PanelOpen && !model.ProgressOpen && model.Page == 0 && model.Services.Selected != null)
                        Monitor.FocusManage();
                    else if (!model.PanelOpen && !model.ProgressOpen && model.Page == 8)
                        ConsolePage.FocusActions();
                }, DispatcherPriority.Loaded);
        };
        model.Notifications.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(model.Notifications.Tab)) Alerts.ScrollToFirst();
            if (model.Notifications.IsOpen) model.ProgressOpen = false;
            if (e.PropertyName == nameof(model.Notifications.IsOpen))
                Dispatcher.UIThread.Post(() =>
                {
                    if (!model.SignedIn || model.PanelOpen) return;
                    if (model.Notifications.IsOpen) Alerts.FocusClose();
                    else Bell.Focus();
                });
        };
        // ScrollViewer and lists handle directional keys during bubbling.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (model.Notifications.IsOpen || model.PanelOpen || !model.SignedIn) return;
            if (model.CanMonitor && e.Key == Key.F12 && e.KeyModifiers == KeyModifiers.None)
            {
                model.OpenConsoleCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (model.Page == 8 && e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
            {
                ConsolePage.Find();
                e.Handled = true;
                return;
            }
            if (e.KeyModifiers != KeyModifiers.Alt) return;
            if (e.Key == Key.Home || e.PhysicalKey == PhysicalKey.Home) model.OpenHomeCommand.Execute(null);
            else if (e.Key == Key.Up || e.PhysicalKey == PhysicalKey.ArrowUp) model.Parent();
            else if (e.Key == Key.Left || e.PhysicalKey == PhysicalKey.ArrowLeft) model.Traverse(false);
            else if (e.Key == Key.Right || e.PhysicalKey == PhysicalKey.ArrowRight) model.Traverse(true);
            else return;
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        KeyDown += (_, e) =>
        {
            if (model.Notifications.IsOpen)
            {
                if (e.Key == Key.Escape)
                {
                    model.Notifications.IsOpen = false;
                    e.Handled = true;
                }
                return;
            }
            if (e.Key == Key.Escape)
            {
                if (model.PanelOpen) model.BackToManagement();
                else if (model.ProgressOpen) model.HideProgressCommand.Execute(null);
                else if (model.Page == 8 && model.Output.Search.Length > 0) model.Output.Search = "";
                else if (model.Page == 8) model.Output.Selected = null;
                else if (model.Page == 7) model.Parent();
                else if (model.Page == 0) Monitor.Escape();
                else if (model.Page == 3 && model.ShowingServices) model.Operations.BackCommand.Execute(null);
                else if (model.Page == 3 && model.ShowingGame && model.AnnouncementFocus != null)
                    model.AllAnnouncementsCommand.Execute(null);
                else return;
                e.Handled = true;
            }
            if (!model.PanelOpen && model.CanMonitor && model.Page is 0 or 7 && e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
            {
                model.OpenModule(0);
                Monitor.FindService();
                e.Handled = true;
            }
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += async (_, _) => await model.Tick();
        Opened += (_, _) => timer.Start();
        bool closing = false, disposed = false;
        Closing += async (_, e) =>
        {
            if (disposed) return;
            e.Cancel = true;
            if (closing) return;
            closing = true;
            timer.Stop();
            await model.Close();
            disposed = true;
            Dispatcher.UIThread.Post(Close);
        };
    }
}
