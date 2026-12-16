using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using static FourOpen.Admin.Desktop.RealmStyle;

namespace FourOpen.Admin.Desktop;

public sealed partial class DomainView : UserControl
{
    private Workspace Workspace => (Workspace)DataContext!;
    private RealmPanel Model => Workspace.Realms;
    private DomainPanel Home => Workspace.Home;
    private DomainRoute Route => Workspace.Route;
    private MonitoringFrame Frame => Home.Frame!;
    private bool Live => Home.Live;
    private DomainRoute? _rendered;
    private readonly Dictionary<DomainRoute, Vector> _positions = [];
    private (long, Guid) _identity;
    private void MoveTo(DomainRoute route) => Workspace.Navigate(route);
    private void OpenWorld(byte group) => MoveTo(new(DomainArea.Realm, Group: group));
    private void Instance(int tab = 0) => MoveTo(new(DomainArea.Instance, tab));
    private void Infrastructure(int tab = 0) => MoveTo(new(DomainArea.Infrastructure, tab));
    private int? _signature;
    private ScrollViewer? _scroll;
    private TextBlock? _updated;
    private bool Small => Bounds.Width < 1060;
    private double ViewHeight => Bounds.Height + 64;
    private bool Low => ViewHeight < 830;
    private double MarginX => Math.Max(Small ? 24 : 40, (Bounds.Width - 1260) / 2);
    private int Gap => Small ? 14 : 22;
    private int Pad => Low || Small ? 16 : 23;

    public DomainView()
    {
        Background = B(Night);
        Focusable = true;
        IsTabStop = false;
        SizeChanged += (_, _) => Draw();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && IsVisible && _observed != null)
            {
                _signature = null;
                Refresh();
            }
        };
        DataContextChanged += (_, _) => Subscribe();
        AttachedToVisualTree += (_, _) => Subscribe();
        DetachedFromVisualTree += (_, _) => Unsubscribe();
    }

    private DomainPanel? _observed;
    private void Unsubscribe()
    {
        if (_observed != null)
        {
            _observed.Changed -= Refresh;
        }
        _observed = null;
    }
    private void Subscribe()
    {
        Unsubscribe();
        if (DataContext is not Workspace workspace || !this.IsAttachedToVisualTree()) return;
        _observed = workspace.Home;
        _observed.Changed += Refresh;
        Refresh();
    }

    private void Refresh()
    {
        if (Home.Frame == null || !Workspace.CanBrowse)
        {
            _signature = null;
            Content = _scroll = null;
            _rendered = null;
            _updated = null;
            _positions.Clear();
            return;
        }
        if (!IsVisible) return;
        var identity = (Frame.Generation, Frame.Cursor.ServerEpoch);
        if (_identity != identity)
        {
            _positions.Clear();
            _rendered = null;
            _identity = identity;
        }
        if (_updated != null) _updated.Text = UpdateText;
        // Keep the visual tree, keyboard focus and scroll position across unchanged samples.
        var stamp = new HashCode();
        stamp.Add(Route);
        foreach (var (group, channel) in Model.Conflicts) stamp.Add((group, channel.Channel.Id, channel.Name));
        foreach (var group in Model.Groups) stamp.Add(Model.Unverified(group));
        stamp.Add(Live);
        stamp.Add(Home.Name);
        if (Route.Area != DomainArea.Realm)
        {
            stamp.Add(Home.Instance?.Instance.Revision);
            stamp.Add(Home.Instance?.AgentVersion);
            stamp.Add(Home.Infrastructure?.Agent.Link);
            stamp.Add(Home.CanMeasure);
            if (Route.Area == DomainArea.Instance && Route.Tab == 0 ||
                Route.Area == DomainArea.Infrastructure && Route.Tab != 2) stamp.Add(Home.Sample);
            else stamp.Add((Home.Sample != null, Home.Sample?.FreeVolumeBytes == 0));
            stamp.Add(Home.Error);
            stamp.Add(Home.Points.LastOrDefault());
            foreach (var group in Model.Groups)
            {
                stamp.Add(Model.Summary(group));
                stamp.Add(Home.Population.ByGroup.GetValueOrDefault(group));
            }
        }
        if (Route.Area == DomainArea.Realm) stamp.Add(ServerName(Model.Group));
        stamp.Add(Model.Instance);
        stamp.Add(Model.Status);
        stamp.Add(Model.Players);
        stamp.Add(Model.Points.LastOrDefault());
        stamp.Add(Model.Directory?.MapState);
        stamp.Add(Model.Directory?.ChannelState);
        stamp.Add(Workspace.Agents.Supported);
        stamp.Add(Model.Group);
        foreach (var id in Model.Groups) { stamp.Add(id); stamp.Add(Model.Name(id)); }
        foreach (var row in Home.Rows)
        {
            stamp.Add(row.Target); stamp.Add(row.Name); stamp.Add(row.VisibleStatus);
            stamp.Add(row.Process); stamp.Add(row.Issue); stamp.Add(row.Normal);
            stamp.Add(row.Link);
        }
        foreach (var item in Model.Channels)
        {
            stamp.Add(item.Channel);
            stamp.Add(item.Hosts == null ? null : string.Join(",", item.Hosts));
        }
        foreach (var map in Model.Directory?.Maps ?? []) stamp.Add(map);
        int next = stamp.ToHashCode();
        if (next == _signature) return;
        // Let the pressed control receive its release. The next monitor tick applies the update.
        if (_rendered == Route && _signature != null && this.GetVisualDescendants().OfType<Button>().Any(b => b.IsPressed)) return;
        _signature = next;
        Draw(true);
    }

    internal Vector ScrollOffset
    {
        get => _scroll?.Offset ?? default;
        set { if (_scroll != null) _scroll.Offset = value; }
    }

    private void Go(int tab) => MoveTo(new(Route.Area, tab, Route.Group, Week: Route.Week));

    private void Draw(bool preserve = false)
    {
        if (Bounds.Width < 1 || _observed == null || !Workspace.CanBrowse || Home.Frame == null || !IsVisible ||
            Route.Area == DomainArea.Realm && !Model.Available) return;
        if (_rendered != null && _scroll != null)
        {
            if (_positions.Count >= 128) _positions.Clear();
            _positions[_rendered] = _scroll.Offset;
        }
        var offset = _positions.GetValueOrDefault(Route);
        preserve = preserve && Route == _rendered;
        _rendered = Route;
        var focus = this.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsFocused)?.Name;
        var body = Route.Area switch
        {
            DomainArea.Instance => Route.Tab switch { 0 => InstanceHome(), 1 => ServerCards(), 4 => Problems(), _ => Services() },
            DomainArea.Infrastructure => InfrastructureBody(),
            _ => Route.Tab switch { 0 => Overview(), 1 => Channels(), 2 => Maps(), _ => Services() }
        };
        _scroll = Scroll(body.Space(MarginX, Low ? 13 : 23, MarginX, 12));
        Content = Row("Auto,Auto,*,Auto", Hero(), Nav(), _scroll, Footer());
        var current = _scroll;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_scroll != current || !IsVisible) return;
            current.Offset = offset;
            if (Workspace.Notifications.IsOpen || Workspace.Reviewing) return;
            if (focus != null && preserve)
                this.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == focus)?.Focus();
            // The clicked control may have been removed along with the previous page.
            if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() == null) Focus();
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private Control Hero()
    {
        var picture = Paint(Route.Area switch
        {
            DomainArea.Instance => Art(5, 400, 975, 355),
            DomainArea.Infrastructure => Art(999, 400, 976, 380),
            _ => Art(6, 5, 975, 375)
        }).Size(Bounds.Width * .78).Pos(HorizontalAlignment.Right, VerticalAlignment.Stretch);
        var glow = Paint(Fade(false, (0, "#112239"), (.23, "#112239"), (.38, "#ED112239"), (.53, "#89112239"), (.75, "#10112239"), (1, "#05112239")));
        var shadow = Paint(Fade(true, (0, "#30102132"), (.46, "#010B1422"), (1, "#D00B1422")));
        var caption = Cap(Route.Area switch { DomainArea.Instance => "Instance", DomainArea.Infrastructure => Home.Name, _ => "Herní server" }, Gold);
        caption.MaxWidth = Bounds.Width * .45;
        var name = Heading(Route.Area switch { DomainArea.Instance => Home.Name, DomainArea.Infrastructure => "Infrastruktura", _ => ServerName(Model.Group) }, Low ? 36 : Small ? 41 : 49);
        name.MaxWidth = Bounds.Width * .58;
        ToolTip.SetTip(name, name.Text);
        var title = V(0, H(9, caption, Rule("#927249").Size(40, 1).Center(), Icon("diamond", 10, Gold)),
            name.Left().Space(-2, 1, 0, 5), (Route.Area == DomainArea.Realm ? Notice() : InstanceNotice()).Left());
        var content = H(Small ? 20 : 27, Heraldry.Emblem(Low ? 79 : Small ? 94 : 108), title);
        return Layers(picture, glow, shadow, content.Left().Space(MarginX - 3)).Size(h: Low ? Math.Clamp(ViewHeight - 570, 115, 151) : Math.Clamp(ViewHeight * .209, 150, 207));
    }

    private Control Notice()
    {
        Control ActionLine(string text, string label, Action click, string tone = Gold)
        {
            var message = Txt(text, Small ? 13 : 14, Light, 500);
            message.MaxWidth = Bounds.Width * .50;
            ToolTip.SetTip(message, text);
            return Act(Box(H(10, Icon("problem", 18, tone), message, Txt(label, 14, tone, 650), Icon("forward", 16, tone))
                .Space(12, Low ? 7 : 10, 12, Low ? 7 : 10), tone == Blue ? "#162C43" : "#30291F", 9,
                tone == Blue ? "#345981" : "#926C33"), click, text + " " + label, "reviewRealm");
        }
        if (!Model.Live) return ActionLine("Čekáme na aktuální údaje.", "Prověřit spojení", () => Workspace.Page = 4, Blue);
        var issue = Model.Rows.Where(x => x.HasIssue).MinBy(x => x.Issue!.Priority);
        if (issue?.Issue?.Problem.Code == ServiceIssueCode.AgentUnavailable)
            return ActionLine("Agent neposílá údaje o procesu.", "Prověřit dohled", () => Workspace.Page = Workspace.Agents.Supported ? 6 : 4, Blue);
        if (issue != null) return ActionLine($"{TitleFor(issue)} · {issue.DetailTitle}", "Prověřit službu", () => ShowService(issue));
        if (Model.Channels.FirstOrDefault(c => c.Conflict) is { } channel)
            return ActionLine($"{channel.Name} je v nabídce, ale mapové služby ho nehlásí.", "Prověřit kanál", () => ShowChannel(channel));
        if (Model.Rows.FirstOrDefault(r => !r.Normal) is { } unknown)
            return ActionLine($"{TitleFor(unknown)} · {unknown.VisibleStatus}", "Zobrazit stav", () => ShowService(unknown), Blue);
        if (Model.Unverified(Model.Group))
            return H(8, Icon("info", 18, Blue), Txt("Obsluhu kanálů zatím nelze ověřit.", 14, Blue, 550));
        return H(8, Icon("ok", 18, Mint), Txt("Všechny sledované služby odpovídají", Low ? 14 : 15, Mint, 550));
    }

    private (string Title, string Icon, string Tip)[] Tabs() => Route.Area switch
    {
        DomainArea.Instance =>
        [
            ("Přehled", "overview", "Zobrazit stav instance a problémy vyžadující pozornost."),
            ("Herní servery", "home", "Porovnat stav a obsazenost herních serverů."),
            ("Společné služby", "layers", "Zkontrolovat služby sdílené všemi servery této instance."),
            ("Infrastruktura", "network", "Zobrazit stav počítače, na kterém běží agent.")
        ],
        DomainArea.Infrastructure =>
        [
            ("Přehled", "overview", "Zkontrolovat stav počítače a dostupnost údajů od agenta."),
            ("Výkon", "pulse", "Zobrazit vytížení procesoru a využití paměti."),
            ("Procesy", "layers", "Zkontrolovat procesy služeb a jejich spojení."),
            ("Úložiště", "drive", "Zkontrolovat volné místo na discích."),
            ("Síť", "network", "Zobrazit síťové údaje hlášené agentem.")
        ],
        _ =>
        [
            ("Přehled", "overview", "Zobrazit stav serveru a vývoj počtu hráčů."),
            ("Kanály", "layers", "Porovnat obsazenost kanálů a jejich přiřazení ke službám."),
            ("Herní mapy", "map", "Zjistit, která služba obsluhuje vybranou mapu."),
            ("Služby", "network", "Zkontrolovat služby tohoto herního serveru.")
        ]
    };

    private Control Nav()
    {
        var items = Tabs();
        var prefix = Route.Area switch { DomainArea.Instance => "instance", DomainArea.Infrastructure => "infra", _ => "realm" };
        var tabs = H(Small ? 20 : 34);
        for (int i = 0; i < items.Length; i++)
        {
            int n = i;
            var tone = Route.Tab == i ? Gold : "#BCCBE0";
            var item = H(9, Icon(items[i].Icon, 18, tone), Txt(items[i].Title, 15, tone, Route.Tab == i ? 650 : 500));
            tabs.Children.Add(Act(Row("*,Auto", item.Space(6, 3, 6), Box(null, Route.Tab == i ? Gold : "Transparent", 2).Size(h: 3))
                .Size(h: Low ? 46 : 57), () => { if (Route.Area == DomainArea.Instance && n == 3) Infrastructure(); else Go(n); },
                items[i].Title, prefix + "Tab" + i, tip: items[i].Tip));
        }
        return Row("Auto,Auto", Box(tabs.Space(MarginX - 5), "#0F1B2C"), Rule());
    }

    private string UpdateText => Home.Frame is { } frame
        ? $"{(Live ? "Poslední aktualizace" : "Poslední známé údaje")} v {frame.CapturedAt.ToLocalTime():HH:mm:ss}" : "";
    private Control Footer()
    {
        _updated = Txt(UpdateText, 12.5, Muted);
        ToolTip.SetTip(_updated, "Místní čas pořízení posledních dostupných údajů.");
        return Row("Auto,*", Rule(), Col("*,Auto", H(8, Icon("clock", 15), _updated),
            Route.Area != DomainArea.Realm && Workspace.Agents.Supported
                ? Link("Dohled agenta", () => Workspace.Page = 6, "agentDetail")
                : Link("Všechny služby", () => Workspace.OpenModule(0), "manage"))).Space(MarginX, 0, MarginX).Size(h: Low ? 36 : 45);
    }
    private Control Card(Control c, int? padding = null) => Box(c, Surface, 14, BorderColor, padding ?? Pad);
    private Control Section(string text) => Txt(text, Small ? 17 : 19, Light, 620);
}
