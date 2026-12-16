using Avalonia;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

internal readonly record struct ServiceTarget(uint Id, byte Group, byte Type, byte Number, Guid? Node)
{
    internal static ServiceTarget From(Service s) => new(s.Id, s.GroupId, s.TypeId, s.InstanceId, s.Binding?.NodeId);
    internal bool Matches(MonitoringFrame frame) =>
        frame.Services.TryGetValue(Id, out var item) && From(item) == this;
}

internal sealed record ServiceListState(string Query, string? Group, string? Type, string? State,
    bool Problems, bool Unverified, bool Running, bool Outages, ServiceOrder Order, string? Grouping, bool Topology);

internal sealed record NavigationRoute(int Page, DomainRoute Domain, ServiceTarget? Target,
    ServiceListState? List, string Tab, int Period, Vector Offset)
{
    internal string? Label { get; init; }
}

internal sealed class NavigationHistory
{
    private readonly List<NavigationRoute> _back = [], _forward = [];
    internal bool CanGoBack => _back.Count != 0;
    internal bool CanGoForward => _forward.Count != 0;
    internal string? Previous => _back.LastOrDefault()?.Label;
    internal event Action? Changed;
    internal void Clear()
    {
        _back.Clear();
        _forward.Clear();
        Changed?.Invoke();
    }
    internal void Prune(Func<NavigationRoute, bool> allowed)
    {
        int removed = _back.RemoveAll(x => !allowed(x));
        removed += _forward.RemoveAll(x => !allowed(x));
        if (removed > 0) Changed?.Invoke();
    }

    private static void Push(List<NavigationRoute> stack, NavigationRoute route)
    {
        if (stack.LastOrDefault() == route) return;
        stack.Add(route);
        if (stack.Count > 64) stack.RemoveAt(0);
    }

    internal void Record(NavigationRoute current)
    {
        Push(_back, current);
        _forward.Clear();
        Changed?.Invoke();
    }

    internal NavigationRoute? Take(bool forward, NavigationRoute? current, Func<NavigationRoute, bool> allowed)
    {
        var source = forward ? _forward : _back;
        while (source.Count > 0)
        {
            var route = source[^1];
            source.RemoveAt(source.Count - 1);
            if (!allowed(route)) continue;
            if (current != null) Push(forward ? _back : _forward, current);
            Changed?.Invoke();
            return route;
        }
        Changed?.Invoke();
        return null;
    }
}

public sealed partial class ServicesViewModel
{
    internal event Action? EnteringDetail;
    partial void OnSelectedChanging(ServiceRowViewModel? value)
    {
        if (value != null && Selected != value) EnteringDetail?.Invoke();
    }

    internal ServiceListState SaveList() => new(Query, Group, Type, State, OnlyProblems, OnlyUnverified, OnlyRunning,
        OnlyOutages, Order, Grouping, Topology);

    internal void RestoreList(ServiceListState state)
    {
        if (SaveList() == state) return;
        Query = state.Query;
        Type = Types.Contains(state.Type) ? state.Type : AllTypes;
        Group = Groups.Contains(state.Group) ? state.Group : AllGroups;
        State = state.State;
        OnlyProblems = state.Problems;
        OnlyUnverified = state.Unverified;
        OnlyRunning = state.Running;
        OnlyOutages = state.Outages;
        Grouping = state.Grouping;
        Order = state.Order;
        Topology = state.Topology;
    }

    internal void LeaveDetail()
    {
        Inspecting = false;
        _returnSelection = null;
        Selected = null;
        OnPropertyChanged(nameof(ListSelection));
    }
}
