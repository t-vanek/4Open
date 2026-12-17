using FourOpen.Game;
using FourOpen.Game.Modules;
using FourOpen.Game.Population;
using FourOpen.Game.Runtime;

namespace TMap.Server.Map;

/// <summary>One local publisher for a known map and assignment. Only values, never sessions,
/// leave the writer. Two fixed areas can share a directory without sharing mutable game state.</summary>
internal sealed class MapPopulation : IDisposable
{
    private readonly RegionRuntime _runtime;
    private readonly PopulationDirectory _directory;
    private readonly RegionAssignment _assignment;
    private readonly EntitySpace _scope;
    private readonly long _layout;
    private readonly FixedRegionLayout? _areas;
    private readonly RegionKey _region;

    internal ModuleHost Modules { get; }

    internal MapPopulation(RegionRuntime runtime, EntitySpace scope, RegionAssignment assignment,
        PopulationDirectory directory, long layout = 1, byte[]? trustedKey = null, FixedRegionLayout? areas = null)
    {
        if (areas != null && areas.Scope != scope) throw new ArgumentException("Wrong map layout.", nameof(areas));
        _areas = areas;
        _region = new RegionKey(scope, assignment.Region, assignment.Generation);
        _runtime = runtime;
        _scope = scope;
        _assignment = assignment;
        _directory = directory;
        _layout = layout;
        Modules = new ModuleHost(Milliseconds, trustedKey);
        Modules.RegisterStatic(new PopulationReporter());
    }

    private long Milliseconds => _runtime.Now.Ticks / TimeSpan.TicksPerMillisecond;

    internal PopulationSnapshot Read() => _directory.Read(_runtime.StartUtc + _runtime.Now);

    internal RegionPopulationSample? CloseStep(MapState state)
    {
        var now = Milliseconds;
        if (Modules.NextDueMs is not { } due || now < due) return null;
        int players = 0;
        foreach (var session in state.ByChar.Values)
            if (state.IsActiveMain(session) && session.Entity.Current?.Key.Space == _scope &&
                (_areas == null || _areas.OwnerOf(GridCell.FromKey(session.CellKey)) == _region))
                players++;

        if (Modules.CloseStep(now, players) is not { } command) return null;
        // An NTP correction must not extend sample lifetime. This projection and its producer
        // use the same local monotonic clock, anchored in UTC at process start.
        var observed = _runtime.StartUtc + TimeSpan.FromMilliseconds(now);
        var sample = new RegionPopulationSample(_scope, _layout, _assignment,
            command.Sequence, observed, command.ActivePlayers);
        return _directory.TryAccept(_assignment.Owner, sample, _runtime.StartUtc + _runtime.Now) ? sample : null;
    }

    public void Dispose() => Modules.Dispose();
}
