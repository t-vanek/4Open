using TMap.Data;
using TMap.Protocol;

namespace TMap.Server.Map;

/// <summary>
/// Monster aggro / retargeting — the map-service half of the C++ <c>m_mapAggro</c> hate table.
/// <see cref="Monster"/> owns the table and the pure arithmetic (<c>SetAggro</c>/<c>LeaveAggro</c> decide who to
/// hate + whether to switch); this file applies the resulting retarget (the C++ <c>CTAICmdChgHost</c> action):
/// set the monster's target/host, flip it into battle, seed the new target's minimal hate, and broadcast the
/// host-change (<c>CS_MONHOST_ACK</c>) to nearby players. Aggro is <b>skill-driven</b> (<c>max(1, GetAggro)</c>,
/// warrior ×1.5), not raw damage — so a monster stays on the highest-cumulative-aggro attacker with a 10%
/// sticky-target hysteresis, and on losing that target re-picks the next-highest in-view attacker before it
/// gives up and goes home.
///
/// <para><b>Deferred (documented — PORT_STATUS.md):</b> the data-driven AI-command table (<c>TMONSTERAI</c>) that
/// wires events→commands; the <c>MT_GOHOME</c> walk-back state (the port pins a monster to its spawn anchor, so
/// disengage collapses straight to <c>MT_NORMAL</c>); call-for-help / low-HP flee (gated by the unloaded
/// <c>m_bCall</c>/<c>m_wKind</c> chart flags); pack/leader aggro spread (<c>SetEventToFollower</c>); the
/// out-of-view previous-host <c>CS_MONHOST_ACK(FALSE)</c> (only in-view players are notified); and the
/// <c>dwAggro</c> magnitude column (live hate = 1/hit until loaded — the mechanics are exact regardless).</para>
/// </summary>
public sealed partial class MapService
{
    private const byte TcontryN = 3;   // TCONTRY_TYPE TCONTRY_N (neutral)

    /// <summary>C++ <c>GetAttackCountry</c> (TMapType.h:149) — the ally-faction override, else the base country.</summary>
    private static byte GetAttackCountry(byte country, byte aidCountry) => aidCountry != TcontryN ? aidCountry : country;

    /// <summary>C++ <c>GetWarCountry</c> for a player (TObjBase.cpp:4962).</summary>
    private static byte WarCountryOf(Character ch) => ch.AidCountry != TcontryN ? ch.AidCountry : ch.Country;

    /// <summary>C++ <c>CTObjBase::Defend</c>'s opening <c>SetAggro</c> (TMonster.cpp:935) — a hostile hit adds hate
    /// and may flip the monster's target. Only a hostile (offensive) skill aggros; a basic attack (no template) is
    /// treated as hostile with the floor aggro of 1 (<c>max(1, GetAggro)</c>).</summary>
    private void Aggravate(Monster mon, AttackerPower p, SkillTemplate? atkTpl, byte level, byte canSelect,
        uint hostId, uint attackId, byte attackType)
    {
        if (atkTpl is { } t && !t.IsNegative) return;                         // a positive skill never aggros
        int aggro = (int)Math.Max(1u, atkTpl?.GetAggro(level) ?? 0u);         // max(1, GetAggro(level))
        byte atkCountry = GetAttackCountry(p.Country, p.AidCountry);
        uint objId = canSelect != 0 ? attackId : hostId;                      // bCanSelect ? attacker : host (TMonster.cpp:939)
        byte objType = canSelect != 0 ? attackType : OtPc;                    // bCanSelect ? bAttackType : OT_PC
        var dec = mon.SetAggro(hostId, objId, objType, atkCountry, p.Class, 0, 0, aggro, active: true);
        if (dec is { } d) ApplyRetarget(mon, d);
    }

    /// <summary>C++ <c>CTAICmdChgHost::ExecAI</c> (TAICmdChgHost.cpp:25) — assign the monster's new host/target,
    /// enter battle on the first pull, seed the target's minimal hate (<c>AddAggro(...,1)</c>), and notify clients
    /// via <c>CS_MONHOST_ACK</c>.</summary>
    private void ApplyRetarget(Monster mon, Monster.AggroTarget dec)
    {
        // A scripted monster does not get the folded retarget. The hate table only *decides*; what
        // that decision means is the chart's business. Fire the C++ event
        // (OnEvent(AT_DEFEND, 0, host, obj, type) — TMonster.cpp:224/236) and let the script's ChgHost /
        // ChgMode commands carry it out.
        if (mon.Ai is not null)
        {
            OnAiEvent(mon, AiTrigger.Defend, 0, dec.HostId, dec.ObjId, dec.ObjType);
            return;
        }

        if (mon.Mode != MtBattle) mon.EnterBattle(NowMs, RecoverInit);        // ChgMode MT_NORMAL → MT_BATTLE
        mon.HostId = dec.HostId;
        mon.TargetId = dec.ObjId;
        mon.TargetType = dec.ObjType;
        // The target's war country — a summon's is its owner's.
        uint who = dec.ObjType == OtPc ? dec.ObjId : dec.HostId;
        byte tc = _state.FindByChar(who)?.Char is { } tch ? WarCountryOf(tch) : (byte)0;
        mon.AddAggro(dec.HostId, dec.ObjId, dec.ObjType, tc, 1);              // ChgHost AddAggro(...,1)
        NotifyHost(mon);
    }

    /// <summary>C++ <c>CTMonster::NotifyHost</c> (TMonster.cpp:2369) — tell nearby players who the monster now
    /// hosts: <c>TRUE</c> to the new host, <c>FALSE</c> to everyone else in view (the previous host, if still in
    /// view, is thereby cleared).</summary>
    private void NotifyHost(Monster mon, ClientSession? prevHost = null)
    {
        if (_log.IsEnabled(LogLevel.Debug))
            _log.LogDebug("[mon] HOST mon {Mon} -> char {Host} (notifying {Count} viewer(s)).", mon.Id, mon.HostId, _state.PlayersAround(mon).Count());
        // The previous host hears FALSE even when it has walked out of view — otherwise its client keeps driving
        // a monster the server no longer lets it move.
        if (prevHost is not null) SendCS_MONHOST_ACK(prevHost, mon.Id, 0);
        foreach (var p in _state.PlayersAround(mon))
            if (p != prevHost)
                SendCS_MONHOST_ACK(p, mon.Id, p.CharId == mon.HostId && _state.CanDriveMonster(p, mon) ? (byte)1 : (byte)0);
    }

    /// <summary>C++ <c>SendCS_MONHOST_ACK</c> (CSSender.cpp:688) — <c>dwMonID · bSet</c>.</summary>
    private static void SendCS_MONHOST_ACK(ClientSession p, uint monId, byte bSet)
    {
        var w = new PacketWriter(Msg.CS_MONHOST_ACK, capacity: 8);
        w.WriteUInt32(monId);
        w.WriteByte(bSet);
        p.Send(w);
    }

    /// <summary>C++ <c>CTMonster::LeaveAggro</c> (TMonster.cpp:87) + the caller's neighbour test: the current
    /// target left (out of range / gone / fled past the leash), so drop its hate and switch to the highest
    /// remaining in-view hostile attacker; a top-aggro survivor that is no longer in view is dropped too (the C++
    /// recurse-drop of a non-neighbour). If nothing hostile remains in view, leave battle and head home
    /// (<see cref="DropAggro"/> → <c>MT_NORMAL</c>).</summary>
    private void Disengage(Monster mon, uint leaveId, byte leaveType, uint nowMs)
        => LeaveAggro(mon, mon.HostId, leaveId, leaveType, nowMs);

    /// <summary>C++ <c>CTMonster::LeaveAggro</c> (TMonster.cpp:87), branch for branch. It is also called for
    /// every monster a player walks away from, fighting or not, so the idle cases matter as much as the
    /// battle ones:
    /// <list type="bullet">
    /// <item>the leaver has no hate but is the current target ⇒ <c>AT_LEAVELB</c> at once;</item>
    /// <item>a monster on its way home ignores the rest (only the erase happens);</item>
    /// <item>the top survivor in view and not already the target ⇒ retarget (<c>AT_DEFEND</c>); already the
    /// target ⇒ nothing; out of view ⇒ drop it too and recurse;</item>
    /// <item>no survivor ⇒ <c>AT_LEAVELB</c>. An idle monster gets it as well: script 1 binds it to a
    /// BATTLE-only <c>ChgMode</c>, so it is a no-op there, and a fighter turns for home.</item>
    /// </list></summary>
    private void LeaveAggro(Monster mon, uint hostId, uint rhId, byte rhType, uint nowMs)
    {
        if (!mon.DelAggro(rhId, rhType) && rhId == mon.TargetId && rhType == mon.TargetType)
        {
            LeaveLb(mon, hostId, rhId, rhType, nowMs);
            return;
        }
        if (mon.Mode == MtGohome) return;

        if (mon.HighestSurvivor() is { } top)
        {
            bool inView = IsNeighbor(mon, top.ObjType, top.ObjId);
            if (!inView) LeaveAggro(mon, top.HostId, top.ObjId, top.ObjType, nowMs);
            else if (top.ObjId != mon.TargetId || top.ObjType != mon.TargetType) ApplyRetarget(mon, top);
            return;
        }
        LeaveLb(mon, hostId, rhId, rhType, nowMs);
    }

    /// <summary>C++ <c>CTMap::FindNeighbor</c> — the player or summon is in the monster's 3×3 view.</summary>
    private bool IsNeighbor(Monster mon, byte type, uint id) => type == OtPc
        ? _state.PlayersAround(mon).Any(p => p.State == EnterState.InGame && p.Char is { CharId: var cid } && cid == id)
        : _state.FindRecall(type, id) is { InMap: true } m && _state.MonstersAround(m).Contains(mon);

    /// <summary>Nothing left to fight. The C++ fires <c>AT_LEAVELB</c> and lets the script decide: script 1 runs
    /// ChgMode (BATTLE → GOHOME) then Gohome, so the monster runs back to its anchor, still driven by its host
    /// client, until AT_ATHOME returns it to roaming.</summary>
    private void LeaveLb(Monster mon, uint hostId, uint rhId, byte rhType, uint nowMs)
    {
        if (mon.Ai is not null)
        {
            if (mon.Mode == MtBattle)
                _log.LogDebug("[mon] LEAVE mon {Mon}: nothing left to fight, AT_LEAVELB (going home).", mon.Id);
            OnAiEvent(mon, AiTrigger.LeaveLb, 0, hostId, rhId, rhType);
            return;
        }
        if (mon.Mode != MtNormal) DropAggro(mon, nowMs);   // script-less monsters keep the built-in reset
    }

    /// <summary>C++ <c>CTAICmdSetHost::ExecAI</c> (TAICmdSetHost.cpp:27) — an idle <b>aggressive</b> monster
    /// acquires a host/target <b>on sight</b> (auto-aggro), without being hit. Gather the 3×3-view players, seed
    /// the first <c>CanHost</c> one (no recency check — the C++ quirk, line 40), then prefer the nearest that
    /// moved within the last <b>3000 ms</b>; a first player who was never host-eligible is lazily activated
    /// (C++ lines 57-64). On a pick the port <b>folds</b> the C++ wake→<c>ChgHost</c>→<c>ChgMode</c> chain
    /// (SetHost only wakes + assigns host + <c>SelectSkill</c>; the target/aggro/BATTLE transition come from the
    /// scripted <c>AT_AICOMPLETE</c> successors) into the <see cref="ApplyRetarget"/>. Returns whether a
    /// host was acquired (the monster is now in <c>MT_BATTLE</c>).
    ///
    /// <para><b>Deferred (documented):</b> the C++ trigger is event-driven (<c>AT_ENTER</c> on a player moving
    /// into view / entering the cell / the monster spawning); the port drives it from the per-tick
    /// <c>RunMonsterAI</c> sweep instead (consistent with its roam/chase), the 3000 ms recency window preserving
    /// the "recently moved" semantics. <c>CanHost</c>'s ghost branch (a dead player within <c>CELL_SIZE/2</c>)
    /// is replaced by the <c>Hp &gt; 0</c> filter (the port doesn't model ghost). The "aggressive" gate itself is
    /// <see cref="Monster.Aggressive"/> — sourced from <c>TAICHART</c> in C++, not yet loaded (defaults off).</para></summary>
    private bool TryAcquireHost(Monster mon, uint nowMs)
    {
        var host = PickHost(mon, nowMs, requireRecentMove: true);
        if (host?.Char is not { CharId: var hostId }) return false;
        ApplyRetarget(mon, new Monster.AggroTarget(hostId, hostId, OtPc));
        return true;
    }
}
