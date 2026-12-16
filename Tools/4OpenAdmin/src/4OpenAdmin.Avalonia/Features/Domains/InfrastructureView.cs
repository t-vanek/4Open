using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using static FourOpen.Admin.Desktop.RealmStyle;

namespace FourOpen.Admin.Desktop;

public sealed partial class DomainView
{
    private static double? MemoryLoad(InfrastructureSample? m) =>
        m?.TotalMemoryBytes is > 0 && m.AvailableMemoryBytes is { } available ? 100d * (m.TotalMemoryBytes.Value - available) / m.TotalMemoryBytes : null;
    private static string Percent(double? value) => value.HasValue ? $"{value:0.#} %" : "—";
    private static string Bytes(long? count)
    {
        if (count == null) return "—";
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
        int scale = 0;
        var n = (double)count.Value;
        while (n >= 1024 && scale < units.Length - 1) { n /= 1024; scale++; }
        return $"{n:0.#} {units[scale]}";
    }
    private static string Rate(long? count) => count == null ? "—" : Bytes(count) + "/s";
    private string MissingMetrics() => !Live ? "Čekáme na obnovení spojení." :
        !Home.CanMeasure ? "Měření systému není v této relaci dostupné." :
        Home.Error ?? (Home.Infrastructure == null ? "Načítáme měření z agenta…" :
        Home.Infrastructure.Agent.Link != AgentLink.Live ? "Agent není dostupný. Stav systému nelze ověřit." :
        "Agent neposkytl aktuální měření systému.");

    private Control InfrastructureBody()
    {
        if (Route.Tab == 2) return Processes();
        var sample = Home.Sample;
        if (sample == null)
        {
            var next = !Home.CanMeasure ? "Pro měření je potřeba podpora Orchestrátoru a přístup ke čtení agenta." :
                "Zkontrolujte spojení a nastavení měření na agentovi. Údaje se obnovují automaticky.";
            var actions = H(20, Link("Procesy služeb", () => Infrastructure(2), "processes"),
                Link("Diagnostika spojení", () => Workspace.OpenModule(4), "inspectConnection"));
            if (Workspace.Agents.Supported)
                actions.Children.Add(Link("Dohled agenta", () => Workspace.OpenModule(6), "inspectAgent"));
            var status = Card(V(9, Info(MissingMetrics(), next, Blue), actions));
            return Route.Tab == 0 && Home.Rows.Length > 0
                ? V(Gap, status, Processes()) : status.Pos(y: VerticalAlignment.Top);
        }

        Control Metric(string name, string icon, string color, Func<InfrastructureSample, double?> select,
            string value, string detail, int tab, string id)
        {
            var title = Col("Auto,*,Auto,Auto", Icon(icon, 20, color), Section(name).Space(10),
                Txt(Home.History.Count > 1
                    ? $"{Home.History[0].MeasuredAtUtc.ToLocalTime():HH:mm:ss} – {sample.MeasuredAtUtc.ToLocalTime():HH:mm:ss}"
                    : "", 12, Muted).Space(0, 0, 9), Route.Tab == 0 ? Icon("right", 17) : new Border());
            var points = Home.History.Select(m => (m.MeasuredAtUtc, select(m))).ToArray();
            Control graph = points.Count(p => p.Item2.HasValue) < 2
                ? Txt(select(sample) == null ? "Bez měření" : "Čekáme na další vzorek…", 13, Muted).Center()
                : new MetricTrend(points, color, tab == 1);
            var card = Card(Row("Auto,Auto,*,Auto", title, Txt(value, Low ? 28 : 34, Light, 650).Space(0, 7),
                graph.Space(0, 7, 0, 9), Txt(detail, 13, Muted, 500)))
                .Size(h: Route.Tab == 0 ? Low ? 179 : 221 : Low ? 208 : 257);
            return Route.Tab == 0 ? Act(card, () => Infrastructure(tab), name, id, tip: $"{name} · {value}\n{detail}\nOtevřít podrobnosti výkonu.") : card;
        }

        var uptime = TimeSpan.FromSeconds(sample.UptimeSeconds);
        var context = Card(V(12, Section("Systém"),
            Pair("Operační systém", sample.Platform + " " + sample.SystemVersion),
            Pair("Architektura", sample.Architecture),
            Pair("Doba běhu systému", $"{uptime.Days} d {uptime.Hours} h {uptime.Minutes} min"),
            Pair("Prostředí agenta", sample.InContainer ? "Kontejner" : "Systém")));
        var agent = Card(V(12, Section("Dohled agenta"),
            Pair("Instance", Home.Name),
            Pair("4OpenAgent", Home.Instance?.AgentVersion ?? "—"),
            Pair("4OpenOrchestrator", Frame.Host?.Version ?? Home.Instance?.Orchestrator?.Version ?? "—"),
            Pair("Poslední měření", sample.MeasuredAtUtc.ToLocalTime().ToString("HH:mm:ss"))));
        var note = Txt(sample.InContainer ?
            "Procesor a paměť vycházejí ze systémových čítačů viditelných v kontejneru. Síť odpovídá rozhraním agenta." :
            "Grafy zobrazují dostupná měření za posledních 10 minut v této relaci.", 13, Muted, wrap: true);

        if (Route.Tab == 3)
        {
            var load = sample.VolumeBytes is > 0 ? 100d * (sample.VolumeBytes - sample.FreeVolumeBytes) / sample.VolumeBytes : null;
            var disk = Card(V(16, Section("Datový svazek agenta"),
                Txt(Bytes(sample.FreeVolumeBytes) + " volných", Small ? 24 : 30, Light, 650),
                load == null ? Txt("Využití nelze určit.", 14, Muted) :
                    new ProgressBar { Height = 10, Value = load.Value, Foreground = B(Blue), Background = B(BorderColor) },
                Pair("Obsazeno", Percent(load)), Pair("Celkem", Bytes(sample.VolumeBytes)),
                Txt("Měří se místo dostupné v adresáři deníku agenta nebo na svazku aplikace.", 14, Muted, wrap: true)));
            return Strip([disk.Pos(y: VerticalAlignment.Top), agent.Pos(y: VerticalAlignment.Top)]);
        }
        if (Route.Tab == 4)
        {
            return V(Gap, Strip([
                Metric("Příjem", "download", Mint, m => m.ReceiveBytesPerSecond, Rate(sample.ReceiveBytesPerSecond), "Data přijatá za sekundu", 4, "receive"),
                Metric("Odesílání", "upload", Blue, m => m.SendBytesPerSecond, Rate(sample.SendBytesPerSecond), "Data odeslaná za sekundu", 4, "send")]),
                Info("Síť agenta", "Součet za aktivní rozhraní viditelná agentovi bez lokální smyčky. Po změně rozhraní se rychlost zobrazí po dvou měřeních.", Blue));
        }
        var charts = Strip([
            Metric("Procesor", "chip", Mint, m => m.CpuPercent, Percent(sample.CpuPercent),
                $"Dostupné logické procesory  {sample.AvailableProcessors}", 1, "cpu"),
            Metric("Paměť", "memory", Blue, MemoryLoad, Percent(MemoryLoad(sample)),
                $"Volno  {Bytes(sample.AvailableMemoryBytes)}   /   {Bytes(sample.TotalMemoryBytes)}", 1, "ram")]);
        if (Route.Tab == 1) return V(Gap, charts, Strip([context, agent]), note);

        Control Quick(string name, string icon, string value, int tab, string id) =>
            Act(Card(Col("Auto,*,Auto", Glyph(icon, Gold, "#382F27", Small ? 31 : 39),
                V(6, Txt(name, 15, Light, 600), Txt(value, Small ? 12.5 : 13.5, Muted, 500)).Space(12).Pos(),
                Icon("right", 16)), Low ? 12 : 17), () => Infrastructure(tab), name, id);
        return V(Gap, charts, Strip([
            Quick("Procesy", "layers", ProcessSummary(), 2, "processes"),
            Quick("Úložiště", "drive", $"Volno  {Bytes(sample.FreeVolumeBytes)}", 3, "storage"),
            Quick("Síť", "network", "↓ " + Rate(sample.ReceiveBytesPerSecond) + "   ↑ " + Rate(sample.SendBytesPerSecond), 4, "traffic")]),
            Col("*,Auto", note.Space(0, 0, 20), Link("Podrobnosti systému", () => Infrastructure(1), "systemDetails")));
    }

    private string ProcessSummary()
    {
        if (!Live || Home.Rows.Length == 0) return "Bez aktuálních údajů";
        var parts = new List<string>();
        var running = Home.Rows.Count(r => r.Health.Process == ServiceStatus.Running);
        var stopped = Home.Rows.Count(r => r.Health.Process == ServiceStatus.Stopped);
        var unknown = Home.Rows.Count(r => r.Process == "Neověřeno");
        var other = Home.Rows.Length - running - stopped - unknown;
        if (running > 0) parts.Add($"{running} běží");
        if (stopped > 0) parts.Add($"{stopped} stojí");
        if (unknown > 0) parts.Add($"{unknown} neověřeno");
        if (other > 0) parts.Add($"{other} v jiném stavu");
        return string.Join(" · ", parts);
    }

    private Control Processes()
    {
        const string columns = "32,*,*,150,150,30";
        var list = V(8, Col("*,Auto", Heading("Procesy služeb", 23),
            Txt(ProcessSummary(), 14, Muted)),
            Col(columns, new Border(), Txt("Služba", 13, Muted), Txt("Umístění", 13, Muted),
                Txt("Spojení", 13, Muted), Txt("Proces", 13, Muted), new Border()).Space(16, 5, 16, 3));
        if (Home.Rows.Length == 0) list.Children.Add(Info("Bez služeb", "V této relaci nejsou dostupné žádné služby.", Blue));
        foreach (var row in Home.Rows.OrderBy(x => x.GroupId).ThenBy(x => x.Id))
        {
            var tone = !Live ? Muted : row.Health.Process switch
            {
                ServiceStatus.Running => Mint, ServiceStatus.Stopped => Gold, _ => Blue
            };
            var title = row.DisplayTitle;
            var link = !Live ? "Neověřeno" : row.Link == "CT nenastaveno" ? "Nenastaveno" : row.Link;
            var line = Col(columns, Icon(row.GroupId == 0 ? "layers" : "home", 19),
                Txt(title, 15, Light, 600), Txt(row.GroupId == 0 ? "Společné služby" : ServerName(row.GroupId), 14, Muted),
                Txt(link, 14, link == "Připojeno" ? Mint : row.Disconnected && Live ? Gold : Muted),
                H(8, Dot(tone), Txt(Live ? row.Process : "Neověřeno", 14, tone, 550)), Icon("right", 17).Space(12));
            list.Children.Add(Act(Card(line, Low ? 12 : 16), () => InspectService(row), title + " · Detail služby", "process" + row.Id,
                tip: $"{title} · {(row.GroupId == 0 ? "Společné služby" : ServerName(row.GroupId))}\nSpojení · {link}   Proces · {(Live ? row.Process : "Neověřeno")}"));
        }
        return list;
    }
}

internal sealed class MetricTrend((DateTimeOffset At, double? Value)[] points, string tone, bool percent) : Control
{
    public override void Render(DrawingContext dc)
    {
        if (Bounds.Width <= 12 || Bounds.Height <= 12) return;
        var span = (points[^1].At - points[0].At).TotalSeconds;
        if (span <= 0) return;
        var max = percent ? 100d : Math.Max(1, points.Max(p => p.Value ?? 0));
        var line = new Pen(B(tone), 2);
        var grid = new Pen(B("#2A3E56"), 1, DashStyle.Dash);
        var baseline = Bounds.Height - 5;
        foreach (var ratio in new[] { 0, .5, 1 })
        {
            var y = 5 + ratio * (baseline - 5);
            dc.DrawLine(grid, new(0, y), new(Bounds.Width, y));
        }
        Point? previous = null;
        var time = points[0].At;
        foreach (var p in points)
        {
            if (p.Value is not double value) { previous = null; continue; }
            var current = new Point(5 + (p.At - points[0].At).TotalSeconds / span * (Bounds.Width - 10),
                baseline - value / max * (baseline - 5));
            if (previous is { } start && p.At - time <= TimeSpan.FromSeconds(5))
                dc.DrawLine(line, start, current);
            else dc.DrawEllipse(B(tone), null, current, 2, 2);
            previous = current;
            time = p.At;
        }
        if (previous is { } last) dc.DrawEllipse(B(tone), new Pen(B(Night), 2), last, 4.5, 4.5);
    }
}
