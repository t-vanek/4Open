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

    internal MainWindow(Workspace model)
    {
        InitializeComponent();
        Branding.Content = RealmStyle.Wordmark();
        model.Page = Workspace.TerminalPage;
        DataContext = model;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!model.SignedIn || !model.TerminalAvailable) return;
            if (e.Key == Key.Escape) e.Handled = ConsolePage.DismissOverlay();
            else if (e.Key == Key.F1 && e.KeyModifiers == KeyModifiers.None)
            {
                ConsolePage.ShowHelp();
                e.Handled = true;
            }
            else if (e.Key == Key.E && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
            {
                ConsolePage.ToggleOutputOptions();
                e.Handled = true;
            }
            else if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
            {
                ConsolePage.Find();
                e.Handled = true;
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // Key repeat generates multiple key-down events. Toggle the feed once on release.
        AddHandler(KeyUpEvent, (_, e) =>
        {
            if (e.Key != Key.F8 || e.KeyModifiers != KeyModifiers.None || !model.SignedIn || !model.TerminalAvailable) return;
            ConsolePage.TogglePause();
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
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
