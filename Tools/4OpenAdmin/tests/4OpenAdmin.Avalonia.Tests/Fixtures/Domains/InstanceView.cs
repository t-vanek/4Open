using Avalonia.Controls;
using Avalonia.Layout;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using static FourOpen.Admin.Desktop.RealmStyle;

namespace FourOpen.Admin.Desktop;

public sealed partial class DomainView
{
    private string ServerName(byte group) => Model.Summary(group)?.Name is { Length: > 0 } name ? name : Model.Name(group);
    private void InspectService(ServiceRowViewModel row) =>
        Workspace.InspectTarget(row.Id, row.Issue?.Dependencies == true ? "policy" : "overview", row.Target);

    private sealed record Problem(string Key, string Title, string Detail, string Action, Action Open);

    private IEnumerable<Problem> ActiveProblems()
    {
        if (!Live) yield break;
        foreach (var row in Home.Rows.Where(r => r.HasIssue).OrderBy(r => r.Issue!.Priority))
        {
            var owner = row.GroupId == 0 ? "Společné služby" : ServerName(row.GroupId);
            yield return new($"service{row.Id}", $"{owner} · {row.DisplayTitle}", row.Issue!.Title,
                "Prověřit službu", () => InspectService(row));
        }
        foreach (var (group, info) in Model.Conflicts.OrderBy(x => x.Group).ThenBy(x => x.Info.Channel.Id))
            yield return new($"channel{group}_{info.Channel.Id}", $"{ServerName(group)} · {info.Name}",
                "Kanál je v nabídce, ale žádná mapová služba ho nehlásí.", "Prověřit kanál",
                () => MoveTo(new(DomainArea.Realm, 1, group, Channel: info.Channel.Id)));
        if (Home.Sample?.FreeVolumeBytes == 0)
            yield return new("disk", "Datový svazek agenta", "Na svazku není volné místo.", "Úložiště", () => Infrastructure(3));
    }

    private Control Problems()
    {
        if (!Live) return Card(Info("Bez aktuálních údajů", "Čekáme na obnovení spojení.", Blue));
        var list = V(12, Heading("Vyžaduje pozornost", 23));
        foreach (var item in ActiveProblems())
        {
            var content = Col("Auto,*,Auto", Icon("problem", 19, Gold),
                V(6, Txt(item.Title, 16, Light, 600, true), Txt(item.Detail, 14, Muted, wrap: true)).Space(14, 0, 14),
                H(9, Txt(item.Action, 14, Gold, 600), Icon("right", 17, Gold)));
            list.Children.Add(Act(Card(content), item.Open, item.Title + " · " + item.Action, "issue_" + item.Key));
        }
        if (list.Children.Count == 1) list.Children.Add(Info("Žádné aktivní problémy", "Stav se mezitím změnil.", Blue));
        return list;
    }

    private Control InstanceNotice()
    {
        Control Line(string text, string tone, string? action = null, Action? open = null)
        {
            var label = Txt(text, Low ? 14 : 15, tone, 550);
            label.MaxWidth = Bounds.Width * .47;
            ToolTip.SetTip(label, text);
            var line = H(9, Icon(tone == Mint ? "ok" : tone == Gold ? "problem" : "info", 18, tone), label);
            if (action == null) return line;
            line.Children.Add(Txt(action, 14, Gold, 600));
            line.Children.Add(Icon("forward", 16, Gold));
            return Act(Box(line.Space(10, 7, 10, 7), "#E0172A40", 9, "#38516C"),
                open, text + " " + action, "reviewInstance");
        }
        if (!Live) return Line("Čekáme na aktuální údaje.", Blue, "Prověřit spojení", () => Workspace.Page = 4);
        if (Route.Area == DomainArea.Infrastructure)
        {
            if (Home.Sample is not { } m) return Line("Procesy služeb  ·  " + ProcessSummary(), Muted);
            if (m.FreeVolumeBytes == 0) return Line("Na datovém svazku není volné místo.", Gold, "Úložiště", () => Infrastructure(3));
            return Line($"{m.Platform}  ·  {m.Architecture}  ·  {m.AvailableProcessors} CPU" +
                (m.InContainer ? "  ·  Agent v kontejneru" : ""), Muted);
        }
        var issues = ActiveProblems().ToArray();
        if (issues.Length > 1)
        {
            var count = issues.Length <= 4 ? $"{issues.Length} problémy" : $"{issues.Length} problémů";
            if (Route.Tab == 4) return Line(count, Gold);
            return Line(count, Gold, issues.Length == 2 ? "Zobrazit oba" : "Zobrazit všechny", () => Instance(4));
        }
        if (issues is [var issue]) return Line(issue.Title + " · " + issue.Detail, Gold, issue.Action, issue.Open);
        if (Home.Rows.FirstOrDefault(r => !r.Normal) is { } unknown)
            return Line($"{TitleFor(unknown)} · {unknown.VisibleStatus}", Blue, "Zobrazit stav", () => InspectService(unknown));
        if (Model.Groups.Any(Model.Unverified)) return Line("U některých serverů nelze ověřit kanály.", Blue, "Herní servery", () => Instance(1));
        return Home.Rows.Length == 0 ? Line("Zatím nejsou dostupné žádné služby.", Blue)
            : Line("Všechny sledované služby odpovídají", Mint);
    }

    private Control Strip(Control[] items)
    {
        var grid = new Grid { ColumnSpacing = Gap };
        foreach (var item in items)
        {
            Grid.SetColumn(item, grid.Children.Count);
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            grid.Children.Add(item);
        }
        return grid;
    }

    private Control InstanceHome()
    {
        var height = Low ? Math.Clamp(ViewHeight - 524, 187, 264) : Math.Clamp(ViewHeight * .30, 240, 310);
        if (!Model.Available)
        {
            var empty = Card(Info("Herní servery", "V této relaci není dostupný žádný herní svět. Ověřte přiřazení Worldu a oprávnění ke čtení skupiny.", Blue));
            return HomeSections(empty);
        }
        var stats = Col($"53*,{Gap},47*", Players(), new Border(), RealmList()).Size(h: height);
        return HomeSections(stats);
    }

    private Control HomeSections(Control stats)
    {
        var stack = V(0, stats);
        if (Home.Shared.Any())
        {
            Control Tile(ServiceRowViewModel row)
            {
                var tone = !Live ? Muted : row.Normal ? Mint : row.HasIssue ? Gold : Blue;
                var icon = row.IsLogin ? "key" : row.IsPatch ? "download" : "book";
                var glyph = Glyph(icon, row.IsLogin ? Gold : row.IsPatch ? Blue : "#C5B2FA",
                    row.IsLogin ? "#392F25" : row.IsPatch ? "#1D334D" : "#302E48", Small ? 33 : 39);
                var state = !Live ? "Bez měření" : row.Normal ? "V provozu" : row.VisibleStatus;
                var body = Col("Auto,*,Auto", glyph, V(5, Txt(TitleFor(row), Small ? 14 : 16, Light, 600),
                    Col("Auto,*", Dot(tone), Txt(state, 13, tone, 500).Space(7))).Pos().Space(Small ? 9 : 14), Icon("right", 16));
                return Act(Card(body, Small || Low ? 12 : 17).Size(h: Low ? 72 : 87),
                    () => InspectService(row), TitleFor(row) + " · " + state, "shared" + row.Id);
            }
            stack.Children.Add(Col("*,Auto", Heading("Společné služby", Low ? 21 : 24),
                Link("Zobrazit všechny", () => Instance(2), "sharedServices", tip: "Zobrazit všechny společné služby instance.")).Space(0, Low ? 9 : 17));
            stack.Children.Add(Strip(Home.Shared.OrderBy(r => r.Issue?.Priority ?? 999).Take(3).Select(Tile).ToArray()).Space(0, Low ? 6 : 10));
        }
        var sample = Home.Sample;
        Control Value(string label, string value) => H(7, Txt(label, 13, Muted), Txt(value, 14, Light, 600));
        var system = sample == null ? Txt(MissingMetrics(), 13.5, Muted) as Control :
            Strip([Value("CPU", Percent(sample.CpuPercent)), Value("Paměť", Percent(MemoryLoad(sample))),
                Value("Volno", Bytes(sample.FreeVolumeBytes)), Value("Příjem", Rate(sample.ReceiveBytesPerSecond))]);
        var hardware = Col("Auto,*,Auto", H(10, Icon("network", 19, Gold), Txt("Infrastruktura", 15, Gold, 600)),
            system.Space(Small ? 15 : 34, 0, 5), Icon("forward", 18, Gold));
        stack.Children.Add(Act(Card(hardware, Low ? 13 : 17), () => Infrastructure(), "Otevřít infrastrukturu",
            "systemStrip").Space(0, Low ? 12 : 22));
        return stack;
    }

    private (string Text, string Tone) ServerState(byte group)
    {
        if (!Live) return ("Bez měření", Muted);
        var rows = Home.Rows.Where(r => r.GroupId == group).ToArray();
        if (rows.Any(r => r.HasIssue) || Model.Conflicts.Any(c => c.Group == group)) return ("Ke kontrole", Gold);
        if (Model.Unverified(group)) return ("Kanály neověřeny", Blue);
        return rows.Length > 0 && rows.All(r => r.Normal) ? ("V provozu", Mint) : ("Neověřeno", Blue);
    }

    private Control RealmList()
    {
        var title = Col("*,Auto", Section("Herní servery"), Link("Všechny", () => Instance(1), "serverList", tip: "Zobrazit všechny dostupné herní servery."));
        var shown = Model.Groups.OrderByDescending(g => ServerState(g).Tone == Gold).Take(3).ToArray();
        Control Line(byte group)
        {
            var state = ServerState(group);
            var players = Home.Population.ByGroup.GetValueOrDefault(group);
            var label = ServerName(group);
            var value = H(6, Icon("players", 17), Txt(players?.ToString("N0") ?? "—", 16, Light, 600), Icon("right", 15));
            var content = Col("Auto,*,Auto,Auto", Dot(state.Tone), Txt(label, 15, Light, 600).Space(10, 0, 5),
                Txt(state.Text, 13, state.Tone, 500).Space(0, 0, Small ? 9 : 22), value);
            return Act(content.Space(4, 0, 2), () => OpenWorld(group), label + " · " + state.Text, "world" + group,
                tip: $"Otevřít server {label} · {state.Text}");
        }
        var lines = new List<Control> { title };
        var rows = "Auto";
        foreach (var group in shown)
        {
            if (lines.Count > 1) { lines.Add(Rule()); rows += ",Auto"; }
            lines.Add(Line(group));
            rows += ",*";
        }
        return Card(Row(rows, lines.ToArray()));
    }

    private Control ServerCards()
    {
        if (Model.Groups.Length == 0)
            return Card(Info("Žádný dostupný herní server", "Zkontrolujte přiřazení Worldu a oprávnění ke čtení skupiny.", Blue));
        var result = V(Gap);
        Control Tile(byte group)
        {
            var state = ServerState(group);
            var summary = Model.Summary(group);
            var players = Home.Population.ByGroup.GetValueOrDefault(group);
            var title = ServerName(group);
            var name = Heading(title, Small ? 23 : 27);
            ToolTip.SetTip(name, title);
            var cover = Layers(Paint(Art(5, 6, 972, 375)), Paint(Fade(false, (0,"#FC0C1B30"), (.54,"#CD102139"), (1,"#250A1422"))),
                Col("Auto,*", Heraldry.Emblem(Small ? 48 : 58), V(4, name, H(7, Dot(state.Tone), Txt(state.Text, 14, state.Tone, 550)))
                    .Space(13, 0, 8).Pos()).Space(Pad)).Size(h: Low ? 95 : 132);
            var maps = Home.Rows.Where(r => r.GroupId == group && r.IsMap).ToArray();
            var content = V(13, Pair("Hráči online", players?.ToString("N0") ?? "—"),
                Pair("Aktivní kanály", summary?.Channels?.ToString() ?? "—"),
                Pair("Kapacita aktivních kanálů", summary?.Capacity?.ToString("N0") ?? "—"),
                Pair("Mapové služby v provozu", !Live || maps.Length == 0 ? "—" : $"{maps.Count(m => m.Normal)} z {maps.Length}"),
                Rule(), H(9, Txt("Otevřít server", 14, Gold, 600), Icon("forward", 17, Gold)).Right());
            return Act(Box(V(0, cover, Box(content, pad: Pad)), Surface, 14, BorderColor),
                () => OpenWorld(group), "Otevřít " + title, "serverCard" + group);
        }
        foreach (var pair in Model.Groups.Chunk(2))
            result.Children.Add(Strip([Tile(pair[0]), pair.Length == 2 ? Tile(pair[1]) : new Border()]));
        return result;
    }
}
