using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Admin.Client;
using static FourOpen.Admin.Desktop.RealmStyle;

namespace FourOpen.Admin.Desktop;

public sealed partial class DomainView
{
    private Control Overview()
    {
        var height = Low ? Math.Clamp(ViewHeight - 431, 219, 306) : Math.Clamp(ViewHeight * .345, 258, 340);
        var cards = Col($"56*,{Gap},44*", Players(), new Border(), LoadPanel()).Size(h: height);
        var section = Col("*,Auto", Heading("Stav služeb", Low ? 21 : 25), Link("Všechny služby", () => Go(3), "services"));
        var services = new Grid();
        void Add(string name, string icon, string color, string bg, IEnumerable<ServiceRowViewModel> rows)
        {
            var set = rows.ToArray();
            if (set.Length == 0) return;
            var target = set.OrderBy(r => r.Issue?.Priority ?? (r.Normal ? 100 : 50)).First();
            var conflict = target.IsMap && target.Normal ? Model.Channels.FirstOrDefault(c => c.Conflict) : null;
            var noAgent = target.Issue?.Problem.Code == ServiceIssueCode.AgentUnavailable;
            var value = !Model.Live ? "Bez aktuálních dat" : noAgent ? "Chybí dohled" :
                conflict != null ? "Prověřit kanál" : !target.Normal ? target.VisibleStatus :
                set.Length == 1 ? "V provozu" : $"{set.Length} z {set.Length} v provozu";
            var tone = !Model.Live ? Muted : noAgent ? Blue : conflict != null ? Gold :
                target.Normal ? Mint : target.Warning ? Gold : Blue;
            var middle = V(6, Txt(name, Small ? 14 : 16, Light, 600), Col("Auto,*", Dot(tone),
                Txt(value, Small ? 12.5 : 13.5, tone, 500).Space(7))).Pos();
            var body = Col("Auto,*,Auto", Glyph(icon, color, bg, Small ? 34 : 42),
                middle.Space(Small ? 10 : 15, 0, 6), Icon("right", 16));
            var button = Act(Card(body, Low || Small ? 12 : 19).Size(h: Low ? Math.Clamp(ViewHeight - 690, 75, 96) : Math.Clamp(ViewHeight * .111, 85, 110)),
                () =>
                {
                    if (conflict != null) ShowChannel(conflict);
                    else if (set.Length == 1 || target.HasIssue) ShowService(target);
                    else if (set.All(r => r.GroupId == 0)) Instance(2);
                    else Go(3);
                }, name + " · " + value, "group" + target.Id);
            ToolTip.SetTip(button, name + " · " + (target.Issue?.Summary ?? value));
            Grid.SetColumn(button, services.Children.Count);
            services.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            services.Children.Add(button);
        }
        services.ColumnSpacing = Gap;
        Add("Herní svět", "home", Gold, "#392F25", Model.Rows.Where(r => r.IsWorld && r.GroupId != 0));
        Add(Model.Rows.Count(r => r.IsMap) > 1 ? "Mapové služby" : "Mapová služba", "map", Blue, "#1D334D",
            Model.Rows.Where(r => r.IsMap && r.GroupId != 0));
        Add(Model.Rows.Any(r => r.GroupId != 0 && !r.IsMap && !r.IsWorld) ? "Další služby" : "Společné služby",
            "layers", "#C5B2FA", "#302E48", Model.Rows.Where(r => r.GroupId == 0 || !r.IsMap && !r.IsWorld));
        return V(0, cards, section.Space(0, Low ? 12 : 22), services.Space(0, Low ? 7 : 13));
    }

    private Control Players()
    {
        var instance = Route.Area == DomainArea.Instance;
        var players = instance ? Home.Population.Total : Model.Players;
        Control Period(string label, bool week) => Act(Box(Txt(label, 13, week == Route.Week ? Gold : Muted, 550)
            .Space(12, 6, 12, 6), week == Route.Week ? "#303849" : "Transparent", 6),
            () => { MoveTo(Route with { Week = week }); }, label, week ? "week" : "day", tip: week ? "Vývoj počtu hráčů za posledních 7 dní." : "Vývoj počtu hráčů za posledních 24 hodin.");
        var select = Box(H(2, Period("24 h", false), Period("7 dní", true)), "#0C1726", 8, pad: 3).Right();
        var since = Frame.ServerNow.AddDays(Route.Week ? -7 : -1);
        var series = (instance ? Home.Points : Model.Points).Where(p => p.Time >= since).ToArray();
        var peak = series.Length == 0 ? "" : $"Maximum {Math.Max(series.Max(p => p.Players), players ?? 0)}";
        if (series.Length != 0 && !Small)
            peak += "   ·   od " + series[0].Time.ToLocalTime().ToString(Route.Week ? "d. M. HH:mm" : "HH:mm");
        var stats = H(15, Txt(players?.ToString() ?? "—", Low ? 33 : 39, Light, 650),
            H(7, Icon("players", 17), Txt(peak, 13.5, Muted, 500)).Space(0, 9));
        Control chart = series.Length > 1 ? new PopulationChart(series) :
            V(9, Icon("pulse", 27, Blue), Txt(series.Length == 0 ? instance ? "Čekáme na čerstvé počty hráčů ze všech dostupných světů." : "Čekáme na aktuální počet hráčů z herního světa." :
            "Graf se zobrazí po dalším měření za minutu.", 13.5, Muted, wrap: true)
            .Left()).Pos();
        return Card(Row("Auto,Auto,*", Col("*,Auto", Section("Hráči online"), select),
            stats.Space(0, Low ? 0 : 4, 0, Low ? 3 : 7), chart));
    }

    private string Missing(bool maps)
    {
        if (Model.Status.Length > 0) return Model.Status;
        var state = maps ? Model.Directory?.MapState : Model.Directory?.ChannelState;
        return state switch
        {
            DirectoryState.Current => maps ? "Pro tento server nejsou přiřazené žádné mapy." : "Přihlášení nenabízí žádné kanály.",
            DirectoryState.Unavailable => "Data se nepodařilo načíst. Další pokus proběhne automaticky.",
            DirectoryState.NotConfigured => maps ? "Pro zobrazení map připojte v Orchestratoru herní databázi serveru." :
                "Pro zobrazení kanálů připojte v Orchestratoru databázi přihlášení.",
            _ => "Načítáme údaje serveru…"
        };
    }

    private static string Tone(ChannelInfo item) => item.Status switch
    {
        "Prověřit" or "Plný" => Red,
        "Vytížený" => Gold,
        "Uspán" => Muted,
        _ => Mint
    };

    private Control ChannelLine(ChannelInfo info, bool selected = false)
    {
        var item = info.Channel;
        var value = H(5, Txt(item.Users.ToString(), 15, Light, 600), Txt($"/ {item.Full}", 14, Muted));
        var name = Col("*,Auto", Txt(info.Name, 14.5, selected ? Gold : Light, 550),
            Txt(info.Status, 13, Tone(info), 500).Space(6, 0, 12));
        var meter = new ProgressBar
        {
            Minimum = 0,
            Maximum = Math.Max(1, (int)item.Full),
            Value = Math.Min(item.Users, (int)item.Full),
            Height = Low ? 6 : 8,
            Foreground = B(Tone(info)),
            Background = B("#293A50"),
            CornerRadius = new(4),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var line = V(Low ? 7 : 10, Col("*,Auto", name, value), meter).Pos();
        var button = Act(Route.Tab == 0 ? line.Space(2, 0, 2) :
            Box(line, selected ? "#1D3047" : "Transparent", 10, selected ? "#56647B" : null, Low ? 14 : 19),
            () => ShowChannel(info), $"{info.Name}, {info.Status}, {item.Users} z {item.Full}", "channel" + item.Id);
        ToolTip.SetTip(button, $"{info.Name} · {info.Status} · {item.Users} z {item.Full} hráčů\n" +
            (info.Conflict ? "Prověřit, proč tento kanál nehlásí žádná mapová služba." :
                "Zobrazit obsazenost a přiřazené mapové služby."));
        return button;
    }

    private Control LoadPanel()
    {
        var channels = Model.Channels;
        var detail = Link(channels.Length > 3 ? $"Všechny ({channels.Length})" : "Detail", () => Go(1), "channels", tip: "Otevřít přehled a obsazenost všech kanálů serveru.");
        var title = Col("*,Auto", Section("Obsazenost kanálů"), detail);
        if (channels.Length == 0) return Card(Row("Auto,*", title, Txt(Missing(false), 14, Muted, wrap: true)));
        var list = channels.OrderByDescending(c => c.Conflict).Take(3).Select(c => ChannelLine(c)).ToArray();
        return Card(Row("Auto," + string.Join(",", Enumerable.Repeat("*", list.Length)), [title, .. list]));
    }
}

internal sealed class PopulationChart(PlayerPoint[] series) : Control
{
    public override void Render(DrawingContext dc)
    {
        var width = Bounds.Width - 74;
        var height = Bounds.Height - 36;
        if (width < 50 || height < 20) return;
        var first = series[0].Time;
        var duration = (series[^1].Time - first).TotalSeconds;
        if (duration <= 0) return;
        var top = Math.Max(2, Math.Ceiling(series.Max(p => p.Players) / 2d) * 2);
        double X(double fraction) => 51 + width * fraction;
        double Y(double value) => 8 + height * (1 - value / top);
        void Label(string str, double x, double y, double align)
        {
            var ft = new FormattedText(str, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(Sans), 11.8, B(Muted));
            dc.DrawText(ft, new Point(x - ft.Width * align, y - ft.Height / 2));
        }
        foreach (var value in new[] { 0, top / 2, top })
        {
            dc.DrawLine(new Pen(B("#35455B"), 1, value == 0 ? null : DashStyle.Dash),
                new(X(0), Y(value)), new(X(1), Y(value)));
            Label(value.ToString("0"), 44, Y(value), 1);
        }
        var segments = duration < 240 ? 1 : 4;
        for (int i = 0; i <= segments; i++)
        {
            var ratio = (double)i / segments;
            var date = first.AddSeconds(duration * ratio).ToLocalTime();
            Label(date.ToString(duration < 86400 ? "HH:mm" : "dd.MM."), X(ratio), Bounds.Height - 8, .5);
        }
        Point PointAt(int i) => new(X((series[i].Time - first).TotalSeconds / duration), Y(series[i].Players));
        var pen = new Pen(B(Mint), 2.3);
        for (int i = 0; i < series.Length;)
        {
            var start = i++;
            while (i < series.Length && (series[i].Time - series[i - 1].Time).TotalSeconds <= 100) i++;
            var end = i - 1;
            var area = new StreamGeometry();
            using (var path = area.Open())
            {
                path.BeginFigure(new(PointAt(start).X, Y(0)), true);
                for (int n = start; n <= end; n++) path.LineTo(PointAt(n));
                path.LineTo(new(PointAt(end).X, Y(0)));
                path.EndFigure(true);
            }
            dc.DrawGeometry(Fade(true, (0, "#6643CCAC"), (1, "#0543CCAC")), null, area);
            for (int n = start + 1; n <= end; n++) dc.DrawLine(pen, PointAt(n - 1), PointAt(n));
            dc.DrawEllipse(B(Mint), new Pen(B(Night), 2), PointAt(end), 4.5, 4.5);
        }
    }
}
