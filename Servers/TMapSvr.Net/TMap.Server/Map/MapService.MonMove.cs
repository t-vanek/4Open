using TMap.Data;
using TMap.Protocol;

namespace TMap.Server.Map;

/// <summary>
/// Client-authoritative monster movement — the port of <c>OnCS_MONMOVE_REQ</c> (CSHandler.cpp:919).
///
/// <para>This engine does not walk a hosted monster on the server. When a monster takes a host, the AI
/// script's <c>Follow</c>/<c>Roam</c> only announces <i>intent</i> to that host client
/// (<c>CS_MONACTION_ACK</c>, see <c>CTAICmdFollow::ExecAI</c>); the client then moves the monster and
/// reports every step back through this packet. The server is the validator, not the mover.</para>
///
/// <para>So without this handler a monster with a host is frozen server-side: it is told to chase, the
/// client chases, and the server throws every position away. It never closes on the player, so the client
/// never reaches a state where it can swing — which is why an unported <c>CS_MONMOVE_REQ</c> presents as
/// "movement works but combat does nothing", with no attack packets on the wire at all.</para>
///
/// <para>Three rules from the C++ worth stating: the sender must be the monster's <b>host</b> (anyone else
/// is silently skipped — this is the anti-cheat boundary); the batch is <b>per-monster</b>, so one bad entry
/// skips only itself; and the relay goes to the nearby players <b>excluding the sender</b>, the mirror of
/// <c>CS_ACTION</c> — the host already knows where it put them.</para>
///
/// <para>Summons (<c>OT_RECALL</c>) take the same packet from their owner (<c>m_dwHostID</c> must be the sender,
/// CSHandler.cpp:972). Placed objects and companions use their own wire type and owner lists.
/// The monster-only home and leash checks do not apply to them.</para>
/// </summary>
public sealed partial class MapService
{
    /// <summary>C++ <c>MAX_ROAMRANGE</c> — a non-battle monster dragged this far from its anchor dies.</summary>
    private const float MaxRoamRange = 3000f;

    // TACTION_TYPE (NetCode.h:962). TaWalk/TaRun/TaFollow already live in MapService.AI.cs / .AiEngine.cs.
    private const byte TaStand = 0, TaDead = 7;

    private void OnCS_MONMOVE_REQ(ClientSession s, PacketReader r)
    {
        // C++ gate: if(!pPlayer->m_pMAP) return;
        if (!_state.TryGetDriver(s, out var driver)) return;

        bool debug = _log.IsEnabled(LogLevel.Debug);
        ushort count = r.ReadUInt16();              // wMonCount
        var moved = new List<Monster>(count);
        var movedRecalls = new List<RecallMon>();

        for (int i = 0; i < count; i++)
        {
            uint monId = r.ReadUInt32();            // dwMonID
            byte objType = r.ReadByte();            // bObjType
            r.ReadByte();                           // bChannel
            r.ReadUInt16();                         // wMapID
            float posX = r.ReadFloat();
            float posY = r.ReadFloat();
            float posZ = r.ReadFloat();
            ushort pitch = r.ReadUInt16();          // wPitch
            ushort dir = r.ReadUInt16();            // wDIR
            byte mouseDir = r.ReadByte();           // bMouseDIR
            byte keyDir = r.ReadByte();             // bKeyDIR
            byte action = r.ReadByte();             // bAction

            if (objType is RecallMon.OtRecall or RecallMon.OtCompanion or RecallMon.OtSelf)
            {
                // Validate the active occurrence and the owner's matching list before any field changes.
                if (_state.DrivenSummon(s, driver, objType, monId) is not { DeleteAsked: false } rec ||
                    rec.Expired(NowMs)) continue;
                if (rec.Hp == 0) { mouseDir = Monster.TkdirN; keyDir = Monster.TkdirN; }
                if (rec.Action == TaDead || posX <= 0 || posZ <= 0) continue;
                rec.MouseDir = mouseDir; rec.KeyDir = keyDir; rec.Action = action;
                rec.Pitch = pitch; rec.Dir = dir; rec.PosY = posY;
                ApplyRecallMove(rec, posX, posZ);
                if (rec.Hp != 0) movedRecalls.Add(rec);
                continue;
            }
            if (objType != Monster.OtMon) continue;

            // The authority check: only the monster's own host may move it.
            if (_state.DrivenMonster(driver, monId) is not { } mon)
            {
                if (debug) _log.LogDebug("[mon] MONMOVE from char {Char} rejected for monster {Mon}.", s.CharId, monId);
                continue;
            }

            // A corpse stops steering; a monster already in the dead animation is skipped outright.
            if (mon.Hp == 0) { mouseDir = Monster.TkdirN; keyDir = Monster.TkdirN; }
            if (mon.Action == TaDead) continue;
            if (posX <= 0 || posZ <= 0) continue;            // C++ rejects non-positive coordinates

            byte prevAction = mon.Action;
            mon.MouseDir = mouseDir; mon.KeyDir = keyDir; mon.Action = action;
            mon.Pitch = pitch; mon.Dir = dir; mon.PosY = posY;

            if (debug)
                _log.LogDebug("[mon] MONMOVE mon {Mon}: ({FromX:F1},{FromZ:F1}) -> ({ToX:F1},{ToZ:F1}) action {Action} mode {Mode}.",
                    mon.Id, mon.PosX, mon.PosZ, posX, posZ, action, mon.Mode);
            ApplyMonsterMove(mon, posX, posZ);

            // Coming to a stand re-arms the MP-regen anchor (C++ m_dwRecoverMPTick = tick + RECOVER_INIT).
            if (prevAction != TaStand && action == TaStand) mon.MpRecovery = new RecoveryTimer(NowMs, RecoverInit);

            if (mon.Mode == MtBattle)
            {
                // Target gone, or dragged past the leash, drops aggro (C++ LeaveAggro, both arms).
                if (ResolveMonTarget(mon) is null)
                    Disengage(mon, mon.TargetId, mon.TargetType, NowMs);
                else if (Distance(mon.StartX, mon.StartZ, mon.PosX, mon.PosZ) > mon.ChaseRange)
                    Disengage(mon, mon.TargetId, mon.TargetType, NowMs);
            }
            else if (mon.Mode == MtGohome)
            {
                if (Distance(mon.StartX, mon.StartZ, mon.PosX, mon.PosZ) <= ZoneHomeSize)
                    OnAiEvent(mon, AiTrigger.AtHome, 0, mon.HostId, mon.TargetId, mon.TargetType);
            }
            else if (Distance(mon.StartX, mon.StartZ, mon.PosX, mon.PosZ) > MaxRoamRange)
            {
                OnMonsterDeath(mon);                 // C++ OnDie(0, OT_NONE, 0) - pulled too far from home
            }

            if (mon.Status != OsDead) moved.Add(mon);
        }

        // A later step in the same batch can synchronously kill or remove an earlier mover.
        // Do not announce a move for the old occurrence after its DIE/DELMON packet.
        moved.RemoveAll(static m => m.Status == OsDead || m.Entity.Owner is null);
        if (moved.Count == 0 && movedRecalls.Count == 0) return;

        // Relay to the neighbours EXCLUDING the sender (C++ if(pChar->m_dwID != pPlayer->m_dwID)).
        var ack = BuildCS_MONMOVE_ACK(moved, movedRecalls);
        foreach (var other in _state.Neighbors(s)) other.Send(ack);
    }

    /// <summary>Applies a validated position: re-buckets the grid cell and exchanges the monster's
    /// appearance with players whose view it entered/left (C++ <c>CTMap::OnMove(CTMonster*)</c>).</summary>
    private void ApplyMonsterMove(Monster mon, float x, float z)
    {
        var diff = _state.MoveMonster(mon, x, z);
        if (!diff.CellChanged) return;
        foreach (var p in diff.Left) SendCS_DELMON_ACK(p, mon.Id, exitMap: false);
        foreach (var p in diff.Entered) SendCS_ADDMON_ACK(p, mon, newMember: false);
    }

    private static float Distance(float x1, float z1, float x2, float z2)
    {
        float dx = x1 - x2, dz = z1 - z2;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>C++ <c>CTPlayer::SendCS_MONMOVE_ACK</c> (CSSender.cpp:1142) — <c>WORD(count)</c> then one
    /// 25-byte block per monster.</summary>
    private static byte[] BuildCS_MONMOVE_ACK(IReadOnlyList<Monster> mons, IReadOnlyList<RecallMon>? recalls = null)
    {
        var w = new PacketWriter(Msg.CS_MONMOVE_ACK);
        w.WriteUInt16((ushort)(mons.Count + (recalls?.Count ?? 0)));
        foreach (var m in mons)
        {
            w.WriteUInt32(m.Id);
            w.WriteByte(Monster.OtMon);
            w.WriteFloat(m.PosX); w.WriteFloat(m.PosY); w.WriteFloat(m.PosZ);
            w.WriteUInt16(m.Pitch); w.WriteUInt16(m.Dir);
            w.WriteByte(m.MouseDir); w.WriteByte(m.KeyDir); w.WriteByte(m.Action);
        }
        foreach (var m in recalls ?? Array.Empty<RecallMon>())
        {
            w.WriteUInt32(m.Id);
            w.WriteByte(m.ObjType);
            w.WriteFloat(m.PosX); w.WriteFloat(m.PosY); w.WriteFloat(m.PosZ);
            w.WriteUInt16(m.Pitch); w.WriteUInt16(m.Dir);
            w.WriteByte(m.MouseDir); w.WriteByte(m.KeyDir); w.WriteByte(m.Action);
        }
        return w.ToArray();
    }
}
