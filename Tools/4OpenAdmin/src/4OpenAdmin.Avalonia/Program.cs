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
        if (DataContext is Workspace { SignedIn: true, Reviewing: false } model)
            model.Notifications.IsOpen = !model.Notifications.IsOpen;
    }

    internal MainWindow(Workspace model)
    {
        InitializeComponent();
        DataContext = model;
        SizeChanged += (_, e) =>
        {
            Classes.Set("short", e.NewSize.Height < 721);
            Shell.ColumnDefinitions[0].Width = new GridLength(e.NewSize.Width < 960 ? 160 : e.NewSize.Width < 1340 ? 178 : 198);
        };
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Workspace.Reviewing) && model.Reviewing)
                Dispatcher.UIThread.Post(() => { if (model.Reviewing) CancelReview.Focus(); });
        };
        model.Notifications.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(model.Notifications.Tab)) Alerts.ScrollToFirst();
            if (e.PropertyName == nameof(model.Notifications.IsOpen))
                Dispatcher.UIThread.Post(() =>
                {
                    if (!model.SignedIn || model.Reviewing) return;
                    if (model.Notifications.IsOpen) Alerts.FocusClose();
                    else Bell.Focus();
                });
        };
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
                if (model.Reviewing) model.CancelServiceCommand.Execute(null);
                else if (model.Page == 0) Monitor.Escape();
                else if (model.Page == 3 && model.ShowingServices) model.Operations.BackCommand.Execute(null);
                else if (model.Page == 3 && model.ShowingGame && model.AnnouncementFocus != null)
                    model.AllAnnouncementsCommand.Execute(null);
                else return;
                e.Handled = true;
            }
            if (!model.Reviewing && model.Page == 0 && e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
            {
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
