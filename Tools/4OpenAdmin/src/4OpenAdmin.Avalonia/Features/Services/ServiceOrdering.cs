using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;

namespace FourOpen.Admin.Desktop;

public enum ServiceColumn { Default, Name, Group, Process, Link, Status, Reply, Players, Ping }

public sealed record ServiceOrder(ServiceColumn Column = ServiceColumn.Default, bool Descending = false)
{
    public ServiceOrder Next(ServiceColumn column) =>
        Column != column ? new(column) : Descending ? new() : new(column, true);

    private string Label(ServiceColumn column, string title) =>
        Column != column ? title : title + (Descending ? " ↓" : " ↑");

    public bool ByName => Column == ServiceColumn.Name;
    public bool ByGroup => Column == ServiceColumn.Group;
    public bool ByProcess => Column == ServiceColumn.Process;
    public bool ByLink => Column == ServiceColumn.Link;
    public bool ByStatus => Column == ServiceColumn.Status;
    public bool ByReply => Column == ServiceColumn.Reply;
    public bool ByPlayers => Column == ServiceColumn.Players;
    public bool ByPing => Column == ServiceColumn.Ping;
    public string Name => Label(ServiceColumn.Name, "Služba");
    public string Group => Label(ServiceColumn.Group, "Skupina");
    public string Process => Label(ServiceColumn.Process, "Proces");
    public string Link => Label(ServiceColumn.Link, "Spojení");
    public string Status(bool live) => Label(ServiceColumn.Status, live ? "Stav" : "Poslední stav");
    public string Reply => Label(ServiceColumn.Reply, "Odpověď");
    public string Players => Label(ServiceColumn.Players, "Hráči");
    public string Ping => Label(ServiceColumn.Ping, "Ping");
    public string? CompactColumn => Column switch
    {
        ServiceColumn.Group => Group, ServiceColumn.Reply => Reply, _ => null
    };
    public string? HiddenColumn => Column switch
    {
        ServiceColumn.Link => Link, ServiceColumn.Process => Process, _ => null
    };
}

public sealed partial class ServicesViewModel
{
    private static readonly StringComparer Names = StringComparer.Create(
        CultureInfo.GetCultureInfo("cs-CZ"), CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
    private const string NoGrouping = "Bez seskupení", ByGroup = "Podle skupiny",
        ByCondition = "Podle provozu", ByType = "Podle typu", ByStatus = "Podle stavu", ByHost = "Podle hostitele";
    public string[] Groupings { get; } = [NoGrouping, ByGroup, ByCondition, ByType, ByHost, ByStatus];
    internal void GroupByEnvironment() => Grouping = ByGroup;
    [ObservableProperty] private string? grouping = NoGrouping;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusHeader))]
    private ServiceOrder order = new();
    public string StatusHeader => Order.Status(Live);

    [RelayCommand] private void Sort(ServiceColumn column) => Order = Order.Next(column);
    [RelayCommand] private void ResetOrder() => Order = new();
    partial void OnOrderChanged(ServiceOrder value) => Filter();
    partial void OnGroupingChanged(string? value) => Filter();

    private static int Severity(ServiceRowViewModel row) => (int)row.Condition * 10 + (row.Health.Response switch
    {
        ServiceResponse.Disconnected => 0, ServiceResponse.Timeout => 1,
        ServiceResponse.Unverified => 2, ServiceResponse.NoData => 3,
        ServiceResponse.Waiting => 4, _ => 5
    });

    // Stable LINQ ordering leaves ties in the original group/ID order.
    private IEnumerable<ServiceRowViewModel> SortRows(IEnumerable<ServiceRowViewModel> rows)
    {
        IEnumerable<ServiceRowViewModel> By<T>(Func<ServiceRowViewModel, T> key, IComparer<T>? comparer = null) =>
            Order.Descending ? rows.OrderByDescending(key, comparer) : rows.OrderBy(key, comparer);

        // Separate missing values before reversing the key. Zero players is a real measurement.
        IEnumerable<ServiceRowViewModel> Metric(Func<ServiceRowViewModel, long?> key)
        {
            var knownFirst = rows.OrderBy(row => key(row) is null);
            return Order.Descending ? knownFirst.ThenByDescending(key) : knownFirst.ThenBy(key);
        }

        return Order.Column switch
        {
            ServiceColumn.Name => By(r => r.Name, Names),
            ServiceColumn.Group => By(r => r.GroupId),
            ServiceColumn.Process => By(r => r.Process, Names),
            ServiceColumn.Link => By(r => r.Link, Names),
            ServiceColumn.Status => By(Severity),
            ServiceColumn.Reply => Metric(r => r.ReplyAgeTicks),
            ServiceColumn.Players => Metric(r => r.Good && r.ShowPlayers ? r.Last?.Users : null),
            ServiceColumn.Ping => Metric(r => r.Good ? r.Last?.PingMs : null),
            _ => rows
        };
    }

    private ServiceRowViewModel[] Arrange(ServiceRowViewModel[] rows)
    {
        var grouping = Topology && Grouping is null or NoGrouping ? ByGroup : Grouping;
        if (grouping is null or NoGrouping)
        {
            foreach (var row in rows) row.Section = null;
            return Order.Column == ServiceColumn.Default ? rows : SortRows(rows).ToArray();
        }

        // Stable secondary ordering within each section. Sorting its own column reverses sections.
        var sorted = SortRows(rows);
        var sections = grouping switch
        {
            ByHost => sorted.GroupBy(r => r.Machine).OrderBy(g => g.Key, Names),
            ByType => sorted.GroupBy(r => r.Type).OrderBy(g => g.Key, Names),
            ByCondition => sorted.GroupBy(r => r.StateLabel).OrderBy(g => g.First().Condition),
            ByStatus => sorted.GroupBy(r => r.Status).OrderBy(g => Severity(g.First())),
            _ => sorted.GroupBy(r => r.Group).OrderBy(g => g.First().GroupId)
        };
        bool reverse = Order.Descending && (grouping, Order.Column) is
            (ByGroup, ServiceColumn.Group) or (ByStatus or ByCondition, ServiceColumn.Status);
        int i = 0;
        foreach (var section in reverse ? sections.Reverse() : sections)
        {
            string? heading = $"{section.Key}   ·   {section.Count()}";
            foreach (var row in section)
            {
                row.Section = heading;
                rows[i++] = row;
                heading = null;
            }
        }
        return rows;
    }
}
