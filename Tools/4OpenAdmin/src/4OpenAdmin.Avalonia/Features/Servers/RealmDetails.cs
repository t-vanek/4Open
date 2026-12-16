using Avalonia.Controls;
using Avalonia.Layout;
using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Admin.Client;
using static FourOpen.Admin.Desktop.RealmStyle;

namespace FourOpen.Admin.Desktop;

public sealed partial class DomainView
{
    private Control Split(Control list, Control detail) =>
        Col($"53*,{Gap},47*", list, new Border(), detail.Pos(y: VerticalAlignment.Top));
    private Control Pair(string key, string value, string color = Light) =>
        Col("*,Auto", Txt(key, Small ? 13 : 14, Muted), Txt(value, Small ? 13 : 14, color, 550));
    private Control Info(string title, string text, string tone) =>
        Box(V(7, Col("Auto,*", Icon(tone == Mint ? "ok" : tone == Gold ? "problem" : "info", 17, tone),
            Txt(title, 14.5, tone, 600, true).Space(8)), Txt(text, 14, "#D7E2EE", 400, true)),
            tone == Gold ? "#342F27" : tone == Mint ? "#153435" : "#1C304B", 9, pad: Small ? 12 : 16);
    private void ShowChannel(ChannelInfo item)
    {
        MoveTo(new(DomainArea.Realm, 1, Model.Group, Channel: item.Channel.Id));
    }
    private void ShowService(ServiceRowViewModel item) => InspectService(item);

    private Control Channels()
    {
        if (Model.Channels.Length == 0) return Card(Info("Kanály", Missing(false), Blue));
        if (Route.Channel is byte id && !Model.Channels.Any(c => c.Channel.Id == id))
            return Card(V(12, Info("Kanál už není dostupný", "Nabídka kanálů se změnila.", Blue),
                Link("Všechny kanály", () => Go(1), "allChannels").Left()));
        var active = Model.Channels.FirstOrDefault(c => c.Channel.Id == Route.Channel) ??
            Model.Channels.FirstOrDefault(c => c.Conflict) ?? Model.Channels[0];
        var lines = V(3);
        foreach (var channel in Model.Channels)
        {
            if (lines.Children.Count > 0) lines.Children.Add(Rule().Space(13, 0, 13));
            lines.Children.Add(ChannelLine(channel, channel == active));
        }
        var left = V(12, Col("*,Auto", Heading("Kanály", 23), Txt($"Přihlášeno celkem  {Model.Channels.Sum(x => (long)x.Channel.Users)}", 14, Muted)), Card(lines, 8));
        var state = active.Channel.Status == 2 ? Info("Kanál je uspán", "Přihlášení jej označuje jako dočasně neaktivní.", Blue) :
            active.Conflict ? Info("Kanál vyžaduje kontrolu", "Hráči ho vidí při přihlášení. Žádná registrovaná mapová služba ho nehlásí.", Gold) :
            active.Hosts == null ? Info("Kanál je v nabídce", "Chybí úplné aktuální hlášení kanálů z herního světa. Obsluhu zatím nelze potvrdit.", Blue) :
            Info("Kanál je v nabídce", "Přihlášení ho nabízí a mapová služba ho hlásí hernímu světu.", Mint);
        var detail = V(Low ? 7 : 16, Col("Auto,*", Icon("layers", 23, Gold).Space(0, 0, 10), Heading(active.Name, 26)), state,
            Pair("Hráči podle přihlášení", active.Channel.Users.ToString()),
            Pair("Hranice zaplnění", active.Channel.Full.ToString()), Rule(),
            Pair("V nabídce přihlášení", "Ano", Mint),
            Pair("Hlášení mapové služby", active.Hosts == null ? "Neověřeno" :
                active.Hosts.Length == 0 ? "Kanál chybí" : "Potvrzeno", active.Hosts == null ? Blue : active.Hosts.Length == 0 ? Gold : Mint));
        if (active.Conflict) detail.Children.Add(Txt("Porovnejte nastavení kanálu u přihlášení a u mapových služeb. Pak ověřte vstup do hry.", 14, Light, 400, true));
        var maps = ServiceRows.Where(x => x.IsMap && x.GroupId == Model.Group &&
            (active.Hosts is not { Length: > 0 } || active.Hosts.Contains(Frame!.Services[x.Id].InstanceId))).ToArray();
        foreach (var map in maps)
            detail.Children.Add(Link(maps.Length == 1 ? "Zobrazit mapovou službu" : TitleFor(map), () => ShowService(map), "host" + map.Id).Left());
        return Split(left, Card(detail));
    }

    private Control Maps()
    {
        var maps = Model.Directory?.Maps ?? [];
        if (maps.Length == 0) return Card(Info("Herní mapy", Missing(true), Blue));
        const int count = 9;
        if (Route.Map is { } selected && !maps.Contains(selected))
            return Card(V(12, Info("Přiřazení mapy už není dostupné", "Konfigurace serveru se změnila.", Blue),
                Link("Herní mapy", () => Go(2), "allMaps").Left()));
        var pageIndex = Route.Map is { } found ? Array.IndexOf(maps, found) / count : Math.Min((maps.Length - 1) / count, Route.MapPage);
        var page = maps.Skip(pageIndex * count).Take(count).ToArray();
        var active = page.FirstOrDefault(m => m == Route.Map) ?? page[0];
        var grid = V(11, Col("*,Auto", Heading("Herní mapy", 23), Txt($"Počet přiřazení  {maps.Length}", 14, Muted)));
        void Move(int step) => MoveTo(Route with { MapPage = pageIndex + step, Map = null });
        if (maps.Length > count)
            grid.Children.Add(Col("*,Auto,*", pageIndex == 0 ? new Border() : Link("Předchozí", () => Move(-1), "prev", "back").Left(),
                Txt($"{pageIndex + 1} / {(maps.Length + count - 1) / count}", 13, Muted),
                (pageIndex + 1) * count >= maps.Length ? new Border() : Link("Další", () => Move(1), "next")));
        foreach (var row in page.Chunk(3))
        {
            var strip = new Grid { ColumnDefinitions = new("*,*,*"), ColumnSpacing = 10 };
            foreach (var item in row)
            {
                var tile = Box(V(5, Txt($"Mapa {item.Id}", Small ? 14 : 16, item == active ? Gold : Light, 650),
                    Txt($"Služba {item.ServerId}", 13, Muted)).Pos().Space(Small ? 10 : 16),
                    item == active ? "#21324A" : Surface, 10, item == active ? Gold : BorderColor);
                var button = Act(Box(tile, Surface, 10).Size(h: Low ? 67 : 82), () => MoveTo(Route with { Map = item }),
                    $"Mapa {item.Id}, služba {item.ServerId}", "map" + strip.Children.Count + "row" + grid.Children.Count,
                    tip: $"Zobrazit přiřazení mapy {item.Id} ke službě {item.ServerId}.");
                Grid.SetColumn(button, strip.Children.Count);
                strip.Children.Add(button);
            }
            grid.Children.Add(strip);
        }
        var service = ServiceRows.FirstOrDefault(r => r.IsMap && r.GroupId == Model.Group &&
            Frame!.Services[r.Id].InstanceId == active.ServerId);
        var detail = V(Low ? 12 : 17, H(10, Icon("map", 23, Gold), Heading("Mapa " + active.Id, 26)),
            Info("Přiřazení podle databáze", "Konfigurace určuje, která služba má oblast obsluhovat. Dostupnost ve hře je potřeba ověřit zvlášť.", Blue),
            Pair("ID mapy", active.Id.ToString()), Pair("Číslo mapové služby", active.ServerId.ToString()),
            Pair("Kanál v konfiguraci", active.Channel.ToString()));
        detail.Children.Add(service == null ? Txt("Přiřazenou službu v dohledu nevidíte.", 14, Muted, wrap: true)
            : Link("Zobrazit mapovou službu", () => ShowService(service), "mapService").Left());
        return Split(grid, Card(detail));
    }

    private static string TitleFor(ServiceRowViewModel row) => row.DisplayTitle;
    private ServiceRowViewModel[] ServiceRows => Route.Area == DomainArea.Realm
        ? Model.Rows.Where(x => x.GroupId == Model.Group).ToArray() : Home.Shared.ToArray();

    private Control Services()
    {
        if (ServiceRows.Length == 0) return Card(Info("Společné služby", "V této relaci nejsou dostupné žádné společné služby.", Blue));
        var list = V(10, Heading(Route.Area == DomainArea.Instance ? "Společné služby" : "Služby serveru", 23));
        foreach (var row in ServiceRows)
        {
            var tone = Light;
            var check = row.IsMap && row.Normal && Model.Channels.Any(c => c.Conflict);
            var state = !Live ? Muted : check ? Gold : row.Normal ? Mint : row.Warning ? Gold : Blue;
            var icon = row.IsWorld ? "home" : row.IsMap ? "map" : row.IsLogin ? "key" :
                row.IsPatch ? "download" : row.IsLog ? "book" : "network";
            var line = Col("Auto,*,Auto,Auto", Icon(icon, 20, tone), Txt(TitleFor(row), Small ? 14 : 15, tone, 600).Space(12),
                H(7, Dot(state), Txt(!Live ? "Bez měření" : check ? "Prověřit kanál" : row.Normal ? "V provozu" : row.VisibleStatus,
                    Small ? 12.5 : 13.5, state, 500)), Icon("right", 16, tone).Space(11));
            list.Children.Add(Act(Box(line.Space(Small ? 12 : 19, 0, Small ? 12 : 18), Surface, 10,
                BorderColor).Size(h: Low ? 53 : Math.Clamp(ViewHeight * .078, 55, 72)),
                () => ShowService(row), TitleFor(row), "srv" + row.Id));
        }
        return list;
    }
}
