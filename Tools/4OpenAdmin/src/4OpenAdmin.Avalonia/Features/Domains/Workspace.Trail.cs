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
