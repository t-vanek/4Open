using FourOpen.Game;

namespace TMap.Server.Map;

/// <summary>
/// The whole in-memory world of this map server. Only ever touched on the batch thread, so it needs no
/// locks (replaces the C++ batch-thread + global lock). It holds the player registry (<see cref="ByChar"/>)
/// and one <see cref="MapGrid"/> per (channel, map) — the C# counterpart of the C++
/// <c>CTChannel</c>→<c>CTMap</c>→<c>CTCell</c> hierarchy. Visibility is the grid's fixed 3×3 cell block
/// (C++ <c>GetNeighbor</c>), replacing the Phase-1 whole-map broadcast. All active occurrences share this map's local ownership marker.
/// </summary>
public sealed partial class MapState
{
    /// <summary>Live/entering players indexed by character id (populated once CS_CONNECT_REQ resolves the char).</summary>
    public Dictionary<uint, ClientSession> ByChar { get; } = new();

    /// <summary>One spatial grid per (channel, map), created on demand — one C++ <c>CTMap</c> per pair.</summary>
    private readonly Dictionary<(byte Channel, ushort MapId), MapGrid> _grids = new();

    /// <summary>Live field monsters indexed by instance id (C++ per-map <c>m_mapTMONSTER</c>, flattened).</summary>
    private readonly Dictionary<uint, Monster> _monsters = new();

    /// <summary>The NPC registry indexed by NPC id (C++ module <c>m_mapTNpc</c>). Static (loaded once at
    /// bring-up); NPCs are not view objects, so they live here rather than in a grid cell.</summary>
    private readonly Dictionary<ushort, Npc> _npcs = new();

    /// <summary>Registers a session under its character id (call once the char id is known, on the batch thread).</summary>
    public void Register(ClientSession s)
    {
        if (s.CharId == 0) return;
        if (s.Entity.Owner is { } owner && owner != Owner)
            throw new InvalidOperationException("The session is still active on another map.");
        if (FindByChar(s.CharId) is { } old && !ReferenceEquals(old, s)) Remove(old);
        ByChar[s.CharId] = s;
    }

    /// <summary>Removes a session from the registry and its grid (batch thread). No-op if never registered.</summary>
    public void Remove(ClientSession s)
    {
        if (ReferenceEquals(FindByChar(s.CharId), s)) ByChar.Remove(s.CharId);
        LeaveWorld(s);
        s.Entity.End(Owner);
    }

    public ClientSession? FindByChar(uint charId) =>
        ByChar.TryGetValue(charId, out var s) ? s : null;

    // ---- spatial grid (C++ CTMap per channel+map) ----

    private MapGrid GridFor(byte channel, ushort mapId)
    {
        var key = (channel, mapId);
        if (!_grids.TryGetValue(key, out var g))
        {
            g = new MapGrid(channel, mapId);
            _grids[key] = g;
        }
        return g;
    }

    /// <summary>
    /// Places a live player into its (channel, map) grid at its current position (C++ <c>CTMap::EnterMAP</c>
    /// cell insertion). Call once the player goes in-game (CS_CONREADY_REQ), before broadcasting its entry.
    /// </summary>
    public void EnterWorld(ClientSession s)
    {
        if (s.Char is null || s.CharId == 0) return;
        if (FindByChar(s.CharId) is { } registered && !ReferenceEquals(registered, s)) return;
        s.Entity.Activate(new EntityKey(Space(s.Channel, s.Char.MapId), EntityKind.Player, s.CharId), Owner);
        var g = GridFor(s.Channel, s.Char.MapId);
        if (s.Grid != g || s.CellKey != MapGrid.KeyOf(s.Char.PosX, s.Char.PosZ)) s.Grid?.Remove(s);
        s.Grid = g;
        g.Add(s);
    }

    /// <summary>Removes a player from its grid (C++ <c>CTMap::LeaveMAP</c> cell removal). No-op if not placed.</summary>
    public void LeaveWorld(ClientSession s)
    {
        if (s.Entity.Owner != Owner) return;
        s.Grid?.Remove(s);
        s.Grid = null;
        s.Entity.Suspend(Owner);
    }

    /// <summary>
    /// Re-buckets a moved player and returns the visibility diff (C++ <c>CTMap::OnMove</c>). The caller must
    /// have already written the new position onto the character. Returns <see cref="CellDiff.None"/> if the
    /// player is not currently placed in a grid.
    /// </summary>
    public CellDiff Relocate(ClientSession s, float newX, float newZ) =>
        s.Entity.Owner == Owner && s.Grid is { } grid ? grid.Relocate(s, newX, newZ) : CellDiff.None;

    /// <summary>
    /// Other players that can see <paramref name="self"/> — the occupants of its 3×3 cell view block,
    /// excluding self (C++ <c>CTMap::GetNeighbor</c>). Empty if the player is not placed in a grid.
    /// </summary>
    public IEnumerable<ClientSession> Neighbors(ClientSession self) =>
        self.Grid?.Neighbors(self) ?? Enumerable.Empty<ClientSession>();

    /// <summary>The full 3×3 view block including self (C++ <c>GetNeighbor</c>) — for the block broadcast.</summary>
    public IEnumerable<ClientSession> InView(ClientSession self) =>
        self.Grid?.InView(self) ?? Enumerable.Empty<ClientSession>();

    /// <summary>The 3×3 block within <c>CELL_SIZE</c> of self, including self (C++ <c>GetNeerPlayer</c>) — for the jump broadcast.</summary>
    public IEnumerable<ClientSession> NearView(ClientSession self) =>
        self.Grid?.NearView(self) ?? Enumerable.Empty<ClientSession>();

    /// <summary>Every in-game player on the server (used for by-name lookups, not for visibility).</summary>
    public IEnumerable<ClientSession> AllInGame()
    {
        foreach (var s in ByChar.Values)
            if (s.State == EnterState.InGame && s.Char is not null)
                yield return s;
    }

    // ---- monsters (C++ CTMap monster occupancy) ----

    /// <summary>Places a monster into its (channel, map) grid cell and the registry (C++ <c>CTMap::EnterMAP</c>
    /// cell insertion). The caller announces it to nearby players.</summary>
    public void AddMonster(Monster m)
    {
        var prior = m.Entity.Current;
        m.Entity.Activate(new EntityKey(Space(m.Channel, m.MapId), EntityKind.Monster, m.Id), Owner);
        if (prior is { } previous)
        {
            var space = previous.Key.Space;
            GridFor(space.Channel, space.MapId).RemoveMonster(m);
        }
        if (FindMonster(m.Id) is { } old && !ReferenceEquals(old, m)) RemoveMonster(old);
        if (prior is null) m.BindHostLookup(_hostSession);
        GridFor(m.Channel, m.MapId).AddMonster(m);
        _monsters[m.Id] = m;
    }

    /// <summary>Removes a monster from its grid cell and the registry (C++ <c>CTMap::LeaveMAP</c>).</summary>
    public void RemoveMonster(Monster m)
    {
        if (m.Entity.Owner != Owner || m.Entity.Current is not { } target ||
            !ReferenceEquals(FindMonster(m.Id), m)) return;
        var space = target.Key.Space;
        if (_grids.TryGetValue((space.Channel, space.MapId), out var g)) g.RemoveMonster(m);
        _monsters.Remove(m.Id);
        m.BindHostLookup(null);
        m.Entity.End(Owner);
    }

    /// <summary>Moves a monster to a new position, re-bucketing its grid cell and reporting the player
    /// visibility diff (C++ <c>CTMap::OnMove(CTMonster*)</c>). No-op diff when it stays in the same cell.</summary>
    public CellDiff MoveMonster(Monster m, float x, float z) =>
        Placement(m.Entity, m.Channel, m.MapId) is not null &&
        _grids.TryGetValue((m.Channel, m.MapId), out var g) ? g.MoveMonster(m, x, z) : CellDiff.None;

    public Monster? FindMonster(uint id) => _monsters.GetValueOrDefault(id);

    /// <summary>Every live monster (registry order) — used by tests / the deferred tick.</summary>
    public IEnumerable<Monster> AllMonsters() => _monsters.Values;

    /// <summary>Monsters in <paramref name="s"/>'s 3×3 view block (C++ <c>CTCell::EnterPlayer</c> monster loop).
    /// Empty if the player is not placed in a grid.</summary>
    public IEnumerable<Monster> MonstersInView(ClientSession s) =>
        s.Grid?.MonstersInView(s.CellKey) ?? Enumerable.Empty<Monster>();

    /// <summary>Players in a monster's 3×3 view block (C++ <c>CTCell::EnterMonster</c> player loop).</summary>
    public IEnumerable<ClientSession> PlayersAround(Monster m) =>
        _grids.TryGetValue((m.Channel, m.MapId), out var g)
            ? g.PlayersAround(m.CellKey) : Enumerable.Empty<ClientSession>();

    // ---- summons (C++ CTCell::m_mapRECALLMON; ids come from the world, apart from field-monster ids) ----

    private readonly Dictionary<ulong, RecallMon> _recalls = new();   // keyed by (object type, id): self-object ids are map-local

    /// <summary>Places a summon on its (channel, map) grid and in the registry (C++ <c>CTMap::EnterMAP(recall)</c>).</summary>
    public void AddRecall(RecallMon m)
    {
        var kind = m.ObjType switch
        {
            RecallMon.OtRecall => EntityKind.Summon,
            RecallMon.OtCompanion => EntityKind.Companion,
            RecallMon.OtSelf => EntityKind.PlacedObject,
            _ => throw new ArgumentOutOfRangeException(nameof(m), "Unknown summon type.")
        };
        var firstPlacement = m.Entity.Id is null;
        var prior = m.Entity.Current;
        m.Entity.Activate(new EntityKey(Space(m.Channel, m.MapId), kind, m.Id), Owner);
        if (prior is { } previous)
        {
            var space = previous.Key.Space;
            GridFor(space.Channel, space.MapId).RemoveRecall(m);
        }
        if (FindRecall(m.ObjType, m.Id) is { } old && !ReferenceEquals(old, m)) RemoveRecall(old);
        if (firstPlacement)
            m.Owner = new SummonOwner(new CharacterId(m.OwnerId), FindByChar(m.OwnerId)?.Entity.Id ?? default);
        GridFor(m.Channel, m.MapId).AddRecall(m);
        _recalls[m.Key] = m;
        m.InMap = true;
    }

    /// <summary>Takes a summon off the grid and out of the registry (C++ <c>CTMap::LeaveMAP</c>).</summary>
    public void RemoveRecall(RecallMon m)
    {
        SuspendRecall(m);
        if (m.Entity.End(Owner)) m.Owner = new SummonOwner(new CharacterId(m.OwnerId), default);
    }

    /// <summary>Teleport removes the summon from visibility but preserves its link to the same player.</summary>
    internal void SuspendRecall(RecallMon m)
    {
        if (m.Entity.Owner != Owner || m.Entity.Current is not { } target ||
            !ReferenceEquals(FindRecall(m.ObjType, m.Id), m)) return;
        var space = target.Key.Space;
        if (_grids.TryGetValue((space.Channel, space.MapId), out var g)) g.RemoveRecall(m);
        _recalls.Remove(m.Key);
        m.InMap = false;
        m.Entity.Suspend(Owner);
    }

    public CellDiff MoveRecall(RecallMon m, float x, float z) =>
        Placement(m.Entity, m.Channel, m.MapId) is not null &&
        _grids.TryGetValue((m.Channel, m.MapId), out var g) ? g.MoveRecall(m, x, z) : CellDiff.None;

    public RecallMon? FindRecall(byte objType, uint id) => _recalls.GetValueOrDefault(((ulong)objType << 32) | id);

    public IEnumerable<RecallMon> RecallsInView(ClientSession s) =>
        s.Grid?.RecallsInView(s.CellKey) ?? Enumerable.Empty<RecallMon>();

    /// <summary>Monsters in a summon's 3×3 view block.</summary>
    public IEnumerable<Monster> MonstersAround(RecallMon m) =>
        _grids.TryGetValue((m.Channel, m.MapId), out var g) ? g.MonstersInView(m.CellKey) : Enumerable.Empty<Monster>();

    /// <summary>Players in a summon's 3×3 view block.</summary>
    public IEnumerable<ClientSession> PlayersAround(RecallMon m) =>
        _grids.TryGetValue((m.Channel, m.MapId), out var g)
            ? g.PlayersAround(m.CellKey) : Enumerable.Empty<ClientSession>();

    // ---- NPCs (C++ module m_mapTNpc — a static registry, not a grid occupant) ----

    /// <summary>Registers an NPC by id (C++ <c>m_mapTNpc.insert</c>). Called at bring-up / by tests.</summary>
    public void AddNpc(Npc n)
    {
        // NPCs are shared by all channels in the legacy map.
        n.Entity.Activate(new EntityKey(Space(0, n.MapId), EntityKind.Npc, n.Id), Owner);
        if (FindNpc(n.Id) is { } old && !ReferenceEquals(old, n)) old.Entity.End(Owner);
        _npcs[n.Id] = n;
    }

    /// <summary>C++ <c>CTMapSvrModule::FindTNpc</c> — the NPC with this id, or null.</summary>
    public Npc? FindNpc(ushort id) => _npcs.GetValueOrDefault(id);

    /// <summary>Every registered NPC (used by the bring-up rebuild / tests).</summary>
    public IEnumerable<Npc> AllNpcs() => _npcs.Values;

    // ---- switches / gates (Phase 32) — per-(channel, map) static view objects, like monsters ----

    // A replacement in the same slot must keep the original packet order of the links.
    private static void ReplaceLink<T>(List<T> links, T old, T replacement) where T : class
    {
        int position = links.IndexOf(old);
        if (position < 0) return;
        if (links.Contains(replacement)) links.RemoveAt(position);
        else links[position] = replacement;
    }

    /// <summary>Places a switch into its (channel, map) grid (cell + id registry).</summary>
    public void AddSwitch(MapSwitch sw)
    {
        sw.Entity.Activate(new EntityKey(Space(sw.Channel, sw.MapId), EntityKind.Switch, sw.SwitchId), Owner);
        var grid = GridFor(sw.Channel, sw.MapId);
        if (grid.FindSwitch(sw.SwitchId) is { } old && !ReferenceEquals(old, sw))
        {
            foreach (var gate in old.Gates)
            {
                ReplaceLink(gate.Switches, old, sw);
                gate.Link(sw);
            }
            old.Gates.Clear();
            old.Entity.End(Owner);
        }
        grid.AddSwitch(sw);
    }

    /// <summary>Places a gate into its (channel, map) grid.</summary>
    public void AddGate(MapGate g)
    {
        g.Entity.Activate(new EntityKey(Space(g.Channel, g.MapId), EntityKind.Gate, g.GateId), Owner);
        var grid = GridFor(g.Channel, g.MapId);
        if (grid.FindGate(g.GateId) is { } old && !ReferenceEquals(old, g))
        {
            foreach (var sw in old.Switches)
            {
                ReplaceLink(sw.Gates, old, g);
                g.Link(sw);
            }
            old.Switches.Clear();
            old.Entity.End(Owner);
        }
        grid.AddGate(g);
    }

    /// <summary>C++ <c>CTMap::FindSwitch</c> — the switch with this id on the given (channel, map), or null.</summary>
    public MapSwitch? FindSwitch(byte channel, ushort mapId, uint id) =>
        _grids.TryGetValue((channel, mapId), out var g) ? g.FindSwitch(id) : null;

    /// <summary>The gate with this id on the given (channel, map), or null (used to accumulate multi-switch gates).</summary>
    public MapGate? FindGate(byte channel, ushort mapId, uint id) =>
        _grids.TryGetValue((channel, mapId), out var g) ? g.FindGate(id) : null;

    /// <summary>Switches / gates in <paramref name="s"/>'s 3×3 view block (empty if not placed in a grid).</summary>
    public IEnumerable<MapSwitch> SwitchesInView(ClientSession s) =>
        s.Grid?.SwitchesInView(s.CellKey) ?? Enumerable.Empty<MapSwitch>();
    public IEnumerable<MapGate> GatesInView(ClientSession s) =>
        s.Grid?.GatesInView(s.CellKey) ?? Enumerable.Empty<MapGate>();

    /// <summary>Players in the 3×3 block around a switch/gate cell on (channel, map) — the state-change broadcast set.</summary>
    public IEnumerable<ClientSession> PlayersAroundCell(byte channel, ushort mapId, uint cellKey) =>
        _grids.TryGetValue((channel, mapId), out var g) ? g.PlayersAroundCell(cellKey) : Enumerable.Empty<ClientSession>();

    /// <summary>Every live switch across all (channel, map) grids — used by the auto-revert sweep.</summary>
    public IEnumerable<MapSwitch> AllSwitches()
    {
        foreach (var g in _grids.Values)
            foreach (var sw in g.AllSwitches())
                yield return sw;
    }
}
