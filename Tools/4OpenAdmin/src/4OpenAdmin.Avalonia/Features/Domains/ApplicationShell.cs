using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using static FourOpen.Admin.Desktop.RealmStyle;

namespace FourOpen.Admin.Desktop;

internal record Crumb(string Name, string Label, Action Open, bool Enabled = true, bool Current = false, string? DisabledReason = null);

public sealed partial class Workspace
{
    internal static readonly string[] ModuleTitles =
        ["Všechny služby", "Předměty", "Oznámení", "Operace", "Diagnostika", "Bezpečnost", "Dohled agenta"];

    internal string InstanceLabel => Home.Name.Length == 0 ? EnvironmentLabel : Home.Name;

    internal List<Crumb> Trail()
    {
        var path = new List<Crumb>();
        void Domain(string id, string label, DomainRoute route) => path.Add(new(id, label, () => Navigate(route)));
        void Module(int page) => path.Add(new("module" + page, ModuleTitles[page], () => OpenModule(page)));
        void Realm(byte group)
        {
            Domain("servers", "Herní servery", new(DomainArea.Instance, 1));
            Domain("server", Realms.Name(group), new(DomainArea.Realm, Group: group));
        }

        if (CanMonitor) path.Add(new("console", "Provozní konzole", OpenConsole));
        if (Page == 8) return path;
        if (CanBrowse) Domain("instance", InstanceLabel, new(DomainArea.Instance));
        if (Page == 0 && !ServiceUnavailable && Services.Selected is { } row)
        {
            if (CanBrowse && row.GroupId == 0)
                Domain("shared", "Společné služby", new(DomainArea.Instance, 2));
            else if (CanBrowse && Realms.Groups.Contains(row.GroupId))
            {
                Realm(row.GroupId);
                Domain("services", "Služby", new(DomainArea.Realm, 3, row.GroupId));
            }
            else Module(0);
            path.Add(new("service", row.DisplayTitle, () => InspectTarget(row.Id, expected: row.Target)));
        }
        else if (Page == 7 && Route.Area == DomainArea.Realm)
        {
            var route = Route;
            Realm(route.Group);
            if (route.Tab > 0) Domain("collection", route.Tab switch { 1 => "Kanály", 2 => "Herní mapy", _ => "Služby" },
                route with { Channel = null, Map = null });
            if (route.Channel is { } id) Domain("channel", Realms.Channels.FirstOrDefault(c => c.Channel.Id == id)?.Name ?? $"Kanál {id}", route);
            if (route.Map is { } map) Domain("map", $"Mapa {map.Id}", route);
        }
        else if (CanBrowse && (Page == 6 || Page == 7 && Route.Area == DomainArea.Infrastructure))
        {
            Domain("infrastructure", "Infrastruktura", new(DomainArea.Infrastructure));
            if (Page == 6) Module(6);
            else if (Route.Tab != 0) Domain("section", Route.Tab switch
                { 1 => "Výkon", 2 => "Procesy", 3 => "Úložiště", _ => "Síť" }, Route);
        }
        else if (Page == 7 && Route.Tab > 0)
            Domain("section", Route.Tab switch { 1 => "Herní servery", 2 => "Společné služby", _ => "Problémy" }, Route);
        else if (Page is >= 0 and < 7) Module(Page);
        return path;
    }

    internal void Parent()
    {
        var path = Trail();
        if (path.Count > 1) path[^2].Open();
    }
}

public sealed class ApplicationShell : UserControl
{
    private Workspace? _model;
    private (double Width, bool Back, bool Forward, bool Live, bool Monitor, bool Browse, string Instance, string Path)? _stamp;
    private List<Crumb> _trail = [];

    public ApplicationShell()
    {
        Background = B(Night);
        SizeChanged += (_, _) => Refresh();
        DataContextChanged += (_, _) => Observe(DataContext as Workspace);
        AttachedToVisualTree += (_, _) => Observe(DataContext as Workspace);
        DetachedFromVisualTree += (_, _) => Observe(null);
    }

    private void Observe(Workspace? model)
    {
        if (_model != null) _model.Home.Changed -= Refresh;
        _model = model;
        if (model != null) model.Home.Changed += Refresh;
        _stamp = null;
        Refresh();
    }

    // The flyout is recreated from the current permissions. Keep the labels intact for screen readers.
    private static (string Icon, string Hint) MenuAction(Crumb item) => item.Name switch
    {
        "console" => ("ConsoleIcon", "Zobrazit živý výpis přihlášené instance (F12)."),
        "module0" => ("ListIcon", "Vyhledat, filtrovat a spravovat dostupné služby (Ctrl+F v přehledu)."),
        "module1" => ("GemIcon", "Vyhledat předměty podle ID nebo názvu."),
        "module2" => ("HornIcon", "Připravit oznámení hráčům a zkontrolovat příjemce."),
        "module3" => ("BookIcon", "Prohlédnout historii zásahů a jejich výsledky."),
        "module4" => ("PulseIcon", "Zkontrolovat spojení s Orchestrátorem a historii výpadků."),
        "module5" => ("ShieldIcon", "Spravovat přístup operátorů a dvoufázové ověření."),
        "module6" => ("ServerIcon", "Zobrazit hlášení agenta a historii kontrol."),
        "retry" => ("RefreshIcon", "Zkusit obnovit spojení bez čekání na další pokus."),
        "auto" => ("PowerIcon", "Zobrazit náhled změny automatického spouštění služeb."),
        "logout" => ("LogoutIcon", "Ukončit tuto relaci a vrátit se k přihlášení."),
        "instance" => ("OverviewIcon", "Otevřít přehled přihlášené instance."),
        "servers" => ("GroupIcon", "Vybrat herní server této instance."),
        "server" => ("CastleIcon", "Otevřít přehled serveru " + item.Label + "."),
        "shared" => ("GroupIcon", "Zobrazit společné služby instance."),
        "services" => ("ListIcon", "Zobrazit služby tohoto herního serveru."),
        "infrastructure" => ("ServerIcon", "Zobrazit výkon, procesy, úložiště a síť."),
        _ => ("ListIcon", "Přejít na " + item.Label)
    };

    private MenuFlyout Menu(Func<IEnumerable<Crumb>> items)
    {
        // Avalonia creates the presenter before Opening. Keep the same observable source
        // while rebuilding the entries for the current route and permissions.
        var entries = new ObservableCollection<MenuItem>();
        var menu = new MenuFlyout { ItemsSource = entries };
        menu.Opening += (_, _) =>
        {
            entries.Clear();
            foreach (var item in items())
            {
                var entry = new MenuItem { Header = item.Label, Name = "goto_" + item.Name, IsEnabled = item.Enabled };
                if (item.Current)
                {
                    entry.ToggleType = MenuItemToggleType.CheckBox;
                    entry.IsChecked = true;
                    ToolTip.SetTip(entry, "Aktuální místo · " + item.Label);
                }
                else
                {
                    var (icon, hint) = MenuAction(item);
                    entry.Icon = IconLabelExtension.Glyph(icon, this);
                    ToolTip.SetTip(entry, item.Enabled ? hint : item.DisabledReason ?? item.Label);
                    entry.Click += (_, _) => item.Open();
                }
                ToolTip.SetShowOnDisabled(entry, true);
                entries.Add(entry);
            }
        };
        return menu;
    }

    private static IEnumerable<Crumb> Tools(Workspace vm)
    {
        if (vm.CanMonitor) yield return new("console", "Provozní konzole", () => vm.OpenModule(8));
        if (vm.Allowed(7)) yield return new("instance", "Přehled instance", () => vm.OpenModule(7));
        for (int i = 0; i < Workspace.ModuleTitles.Length; i++)
        {
            var page = i;
            if (vm.Allowed(page)) yield return new("module" + page, Workspace.ModuleTitles[page], () => vm.OpenModule(page));
        }
        if (vm.Connection.RetryVisible && vm.Connection.CanRetry)
            yield return new("retry", "Připojit ihned", () => vm.Connection.RetryCommand.Execute(null));
        if (vm.CanMonitor)
            yield return new("auto", "AutoStart · " + vm.AutoState,
                () => vm.PreviewServiceCommand.Execute("AutoStart"), vm.CanAuto && !vm.Busy,
                DisabledReason: vm.Busy ? "Počkejte na dokončení aktuální operace." : vm.AutoHint);
        if (!vm.Busy) yield return new("logout", "Odhlásit se", () => vm.LogoutCommand.Execute(null));
    }

    internal void Refresh()
    {
        if (_model is not { } vm || Bounds.Width < 1) return;
        _trail = vm.Trail();
        var stamp = (Bounds.Width, vm.CanGoBack, vm.CanGoForward, vm.Live, vm.CanMonitor, vm.CanBrowse, vm.InstanceLabel,
            string.Join("/", _trail.Select(c => c.Name + "=" + c.Label)));
        if (_stamp == stamp) return;
        _stamp = stamp;
        var small = Bounds.Width < 1080;
        var gap = small ? 8 : 15;
        Button Arrow(bool forward)
        {
            bool available = forward ? vm.CanGoForward : vm.CanGoBack;
            var label = forward ? "Vpřed  (Alt+→)" : "Zpět  (Alt+←)";
            var b = Act(Icon(forward ? "right" : "back", 18, available ? Light : "#57687D").Size(30, 35),
                () => vm.Traverse(forward), label, forward ? "goForward" : "goBack");
            b.IsEnabled = available;
            return b;
        }

        var logo = H(8, Wordmark());
        if (Bounds.Width >= 1240) logo.Children.Add(Txt("ADMIN", 11, Gold, 650, track: 1.75));
        var left = H(gap, Act(logo, vm.OpenHome, vm.CanMonitor ? "Provozní konzole (Alt+Home)" : "Diagnostika spojení", "logo"),
            Rule().Size(1, 23).Center(), H(1, Arrow(false), Arrow(true)));
        var shortcuts = H(7, Icon("overview", 17, Gold), Txt("Nástroje", 14, Light, 550), Icon("down", 12));
        var tools = Act(shortcuts.Space(6, 9, 6, 9), null, "Nástroje", "modules");
        ToolTip.SetTip(tools, "Otevřít dostupné nástroje a možnosti odhlášení.");
        tools.Flyout = Menu(() => Tools(vm));
        var connection = Act(Icon("pulse", 18, vm.Live ? Mint : Gold).Size(28, 35),
            () => vm.OpenModule(4), "Diagnostika spojení", "connection");
        ToolTip.SetTip(connection, vm.Live ? "Připojeno · Otevřít diagnostiku spojení" : "Bez čerstvých údajů · Otevřít diagnostiku spojení");
        var right = H(gap, connection, tools, Rule().Size(1, 23).Center());
        if (vm.Page == 8)
        {
            // Keep the signed-in instance visible even though it is now a child of the console.
            var name = Txt(vm.InstanceLabel, 14, Light, 550);
            name.MaxWidth = small ? 135 : 240;
            var target = H(7, Icon("layers", 18, Gold), name);
            if (vm.Allowed(7))
            {
                target.Children.Add(Icon("right", 12));
                right.Children.Insert(0, Act(target.Space(5, 8, 5, 8), () => vm.OpenModule(7),
                    "Přehled instance " + vm.InstanceLabel, "instance"));
            }
            else
            {
                ToolTip.SetTip(target, vm.InstanceLabel);
                right.Children.Insert(0, target);
            }
        }
        left.Measure(Size.Infinity);
        right.Measure(Size.Infinity);
        double margin = small ? 20 : 37;
        var available = Bounds.Width - margin - 83 - left.DesiredSize.Width - right.DesiredSize.Width - 2 * gap;
        var focus = this.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsFocused)?.Name;
        var middle = Breadcrumbs(available, small);
        Content = Row("*,Auto", Col("Auto,*,Auto", left, middle.Space(gap, 0, gap), right).Space(margin, 0, 83), Rule());
        if (focus != null) this.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == focus && b.IsEnabled)?.Focus();
    }

    private Control Breadcrumbs(double available, bool small)
    {
        var path = H(small ? 6 : 10);
        path.ClipToBounds = true;
        var full = string.Join("  ›  ", _trail.Select(c => c.Label));
        var names = new List<TextBlock>();
        bool servicePicker = Bounds.Width < 1060 && _trail.Count > 1 && _trail[^1].Name == "service";
        void Fill(bool compact)
        {
            path.Children.Clear();
            names.Clear();
            bool overflow = false;
            for (int i = 0; i < _trail.Count; i++)
            {
                var index = i;
                var crumb = _trail[i];
                var last = i == _trail.Count - 1;
                bool switcher = servicePicker && i == _trail.Count - 2;
                if (crumb.Name == "console" && !last)
                {
                    var terminal = H(6, Icon("terminal", 18, Gold));
                    if (!compact) terminal.Children.Add(Txt(crumb.Label, small ? 13 : 14, Light, 500));
                    var home = Act(terminal.Space(2, 8, 2, 8), crumb.Open, "Provozní konzole (F12)", "openConsole");
                    ToolTip.SetTip(home, "Provozní konzole (F12)\n" + full);
                    path.Children.Add(home);
                    continue;
                }
                if (compact && i > 0 && !last && crumb.Name != "instance" && (servicePicker || crumb.Name != "server") && !switcher)
                {
                    if (overflow) continue;
                    overflow = true;
                    path.Children.Add(Icon("right", 12));
                    var more = Act(Box(Txt("···", 17, Light, 650).Center(), "#1A2A40", 7).Size(32, 27),
                        null, "Rozbalit cestu", "overflow");
                    more.Flyout = Menu(() => _trail.Select((c, n) =>
                        n == _trail.Count - 1 ? c with { Current = true, Enabled = false } : c));
                    ToolTip.SetTip(more, "Zobrazit celou cestu\n" + full);
                    path.Children.Add(more);
                    continue;
                }
                if (i > 0) path.Children.Add(Icon("right", 12));
                var text = Txt(switcher ? "Služby" : crumb.Label, small ? 13 : 14, last ? Gold : Light, last ? 650 : 500);
                names.Add(text);
                if (switcher)
                {
                    var toggle = Act(H(6, text, Icon("down", 14, Gold)).Space(2, 8, 2, 8),
                        () => _model?.ChooseServiceCommand.Execute(null), "Vybrat službu", "chooseService");
                    ToolTip.SetTip(toggle, "Otevřít seznam služeb a vybrat jinou službu.");
                    path.Children.Add(toggle);
                }
                else if (last)
                {
                    text.Name = "currentLocation";
                    text.Focusable = true;
                    ToolTip.SetTip(text, full);
                    path.Children.Add(text);
                }
                else
                {
                    var button = Act(text.Space(2, 8, 2, 8), () => _trail[index].Open(), crumb.Label, crumb.Name);
                    ToolTip.SetTip(button, "Přejít na " + crumb.Label + "\n" + full);
                    path.Children.Add(button);
                }
            }
            path.Measure(Size.Infinity);
        }
        Fill(false);
        if (_trail.Count > 1 && path.DesiredSize.Width > available) Fill(true);
        var excess = path.DesiredSize.Width - available;
        foreach (var label in names.OrderByDescending(x => x.Name == null ? x.DesiredSize.Width : 0))
        {
            if (excess <= 0) break;
            var trim = Math.Min(excess, Math.Max(0, label.DesiredSize.Width - 60));
            label.MaxWidth = label.DesiredSize.Width - trim;
            excess -= trim;
        }
        return path;
    }
}
