using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed record Neighbour(uint Id, string Name, string Relation, bool Available, bool Warning, string Detail);

public sealed partial class ServicesViewModel
{
    [ObservableProperty] private ServiceRowViewModel? graphFocus;
    [ObservableProperty] private Neighbour[] upstream = [], downstream = [];
    [ObservableProperty] private string graphNote = "", pageLabel = "";
    [ObservableProperty] private bool hasPreviousNodes, hasNextNodes, graphAvailable;
    private const int PageSize = 3;
    private int _nodePage;
    private ServiceRowViewModel? _browsed;

    [RelayCommand]
    private void BrowseGraph(string direction)
    {
        if (!GraphAvailable || GraphFocus == null || Rows.Count == 0) return;
        int index = Rows.IndexOf(GraphFocus);
        var next = Rows[index < 0 ? 0 : (index + (direction == "next" ? 1 : -1) + Rows.Count) % Rows.Count];
        if (Selected != null) FocusService(next.Id);
        else
        {
            _browsed = next;
            RefreshGraph();
        }
    }


    private void RefreshGraph()
    {
        if (!Topology || _frame == null || !Live || !_frame.HasObservation || Rows.Count == 0 && !Inspecting)
        {
            _browsed = GraphFocus = null;
            Upstream = Downstream = [];
            GraphAvailable = false;
            _nodePage = 0;
            PageLabel = "";
            HasPreviousNodes = HasNextNodes = false;
            GraphNote = Empty ? "Výběru neodpovídá žádná služba." : PolicySummary;
            return;
        }
        if (Selected != null || _browsed != null && !Rows.Contains(_browsed)) _browsed = null;
        var focus = Selected ?? _browsed ?? Rows.FirstOrDefault();
        if (focus == null) return;
        if (focus != GraphFocus) _nodePage = 0;
        GraphFocus = focus;
        GraphAvailable = true;
        var left = (focus.Advice?.Checks ?? []).GroupBy(x => x.TargetId)
            .Select(g => Node(g.Key, g)).OrderByDescending(x => x.Warning).ThenBy(x => x.Id).ToArray();
        var right = new List<Neighbour>();
        foreach (var other in _all)
        {
            if (other.Id == focus.Id || other.Advice == null) continue;
            var links = other.Advice.Checks.Where(x => x.TargetId == focus.Id && x.Kind != DependencyKind.ConflictsWith).ToArray();
            if (links.Length > 0) right.Add(Node(other.Id, links));
        }
        var pages = Math.Max(1, (Math.Max(left.Length, right.Count) + PageSize - 1) / PageSize);
        _nodePage = Math.Clamp(_nodePage, 0, pages - 1);
        // Keep the shorter branch visible while paging through the longer branch.
        Neighbour[] Slice(IReadOnlyCollection<Neighbour> items) => items.Skip(Math.Min(_nodePage,
            Math.Max(0, (items.Count - 1) / PageSize)) * PageSize).Take(PageSize).ToArray();
        var before = Slice(left);
        var after = Slice(right.OrderByDescending(x => x.Warning).ToArray());
        if (!Upstream.SequenceEqual(before)) Upstream = before;
        if (!Downstream.SequenceEqual(after)) Downstream = after;
        HasPreviousNodes = _nodePage > 0;
        HasNextNodes = _nodePage + 1 < pages;
        PageLabel = pages > 1 ? $"{_nodePage + 1} / {pages}" : "";
        GraphNote = $"{focus.Name}   ·   {focus.ShortGroup}";
    }

    private Neighbour Node(uint id, IEnumerable<DependencyCheck> links)
    {
        var row = _byId.GetValueOrDefault(id);
        var ordered = links.OrderBy(x => x.State == CheckState.Satisfied || x.State == CheckState.Informational).ToArray();
        var main = ordered[0];
        var text = main.Kind switch
        {
            DependencyKind.WorldRestart => "Restart Worldu",
            DependencyKind.RequiresHealthy => "Odezva",
            DependencyKind.RequiresRegistration => "Registrace",
            DependencyKind.ConflictsWith => "Konflikt",
            DependencyKind.Wants => "Volitelná vazba",
            DependencyKind.After => "Pořadí startu",
            DependencyKind.StopWith => "Odstávka",
            _ => "Běh služby"
        };
        bool warning = main.State is not (CheckState.Satisfied or CheckState.Informational);
        var status = main.State switch
        {
            CheckState.Unknown => "Neověřeno",
            CheckState.Missing => "Chybí služba",
            CheckState.Cycle => "Cyklus",
            CheckState.Unmet => "Nesplněno",
            _ => row?.StateLabel ?? ""
        };
        return new(id, row?.Name ?? $"#{id}", text + (ordered.Length > 1 ? $" +{ordered.Length - 1}" : ""),
            row != null, warning, status);
    }

    [RelayCommand] private void PageNodes(string direction)
    {
        _nodePage += direction == "next" ? 1 : -1;
        RefreshGraph();
    }

    [RelayCommand] private void FocusService(uint id)
    {
        if (!GraphAvailable || _frame == null || !_byId.ContainsKey(id)) return;
        Inspect(id, _frame.Cursor.ServerEpoch);
        DetailTab = "policy";
    }
}

// One curved edge per visible node. The arrow shows the direction of influence.
public sealed class GraphEdges : Avalonia.Controls.Control
{
    public static readonly StyledProperty<Neighbour[]?> NodesProperty =
        AvaloniaProperty.Register<GraphEdges, Neighbour[]?>(nameof(Nodes));
    public Neighbour[]? Nodes { get => GetValue(NodesProperty); set => SetValue(NodesProperty, value); }
    public bool Incoming { get; set; }
    static GraphEdges() => AffectsRender<GraphEdges>(NodesProperty);
    private static readonly Pen Line = new(Brush.Parse("#6189A6"), 1.6);
    private static readonly Pen Warning = new(Brush.Parse("#E5AA60"), 1.6);
    public override void Render(DrawingContext context)
    {
        if (Nodes is not { Length: > 0 } nodes) return;
        var w = Bounds.Width;
        var midpoint = Bounds.Height / 2;
        for (var i = 0; i < nodes.Length; i++)
        {
            double y = midpoint + (i - (nodes.Length - 1) / 2d) * 90;
            var a = Incoming ? y : midpoint;
            var b = Incoming ? midpoint : y;
            var pen = nodes[i].Warning ? Warning : Line;
            var path = new StreamGeometry();
            using (var g = path.Open())
            {
                g.BeginFigure(new(0, a), false);
                g.CubicBezierTo(new(w * .6, a), new(w * .4, b), new(w, b));
                g.EndFigure(false);
            }
            context.DrawGeometry(null, pen, path);
            context.DrawLine(pen, new(w - 6, b - 4), new(w, b));
            context.DrawLine(pen, new(w - 6, b + 4), new(w, b));
        }
    }
}
