using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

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
        DataContext = model;
        SizeChanged += (_, e) => ServiceBanner.Height = e.NewSize.Height < 740 ? 122 : 174;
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
