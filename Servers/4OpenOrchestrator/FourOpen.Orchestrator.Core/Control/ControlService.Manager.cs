using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Orchestrator.Core.Control;

/// <summary>
/// Operator login / authority, topology lists, and service monitoring/control — the manager-facing
/// admin surface (C++ <c>OnCT_OPLOGIN_REQ</c>, <c>OnCT_SERVICESTAT_REQ</c>, <c>OnCT_SERVICECONTROL_REQ</c>,
/// <c>OnCT_SERVICEMONITOR_REQ</c>, …) plus the ACK builders from <c>Sender.cpp</c>.
/// </summary>
public sealed partial class ControlService
{
    /// <summary>Operator login: authenticate via TOPLogin, register the manager, and burst the topology
    /// lists + auto-start flag. C++ OnCT_OPLOGIN_REQ.</summary>
    private async Task OnCT_OPLOGIN_REQ(ManagerSession mgr, PacketReader r)
    {
        string id = r.ReadString();
        string pw = r.ReadString();

        int authority = await OpLoginAuthorityAsync(id, pw);
        if (authority == 0)
        {
            mgr.Send(BuildOpLoginAck(1, 0, 0));
            return;
        }

        if (_state.FindManagerByName(id) is not null)
        {
            mgr.Send(BuildOpLoginAck(2, 0, 0));
            return;
        }

        _state.ManagerSeq++;
        mgr.IsManager = true;
        mgr.Authority = (byte)authority;
        mgr.Id = _state.ManagerSeq;
        mgr.StrId = id;
        _state.Managers.Add(mgr);

        mgr.Send(BuildOpLoginAck(0, mgr.Authority, mgr.Id));
        SendManagerTopology(mgr);
        _log.LogInformation("Operator '{Id}' logged in (authority {Auth}).", id, authority);
    }

    private void SendManagerTopology(ManagerSession mgr)
    {
        mgr.Send(BuildGroupList());
        mgr.Send(BuildMachineList());
        mgr.Send(BuildSvrTypeList());
        mgr.Send(new PacketWriter(Msg.CT_SERVICEAUTOSTART_ACK).WriteByte(_state.AutoStart ? (byte)1 : (byte)0).ToArray());
    }

    /// <summary>Status-tool login (read-only). C++ OnCT_STLOGIN_REQ.</summary>
    private async Task OnCT_STLOGIN_REQ(ManagerSession mgr, PacketReader r)
    {
        string id = r.ReadString();
        string pw = r.ReadString();
        int authority = await OpLoginAuthorityAsync(id, pw);
        if (authority == 0 || _state.FindManagerByName(id) != null)
        {
            mgr.Send(new PacketWriter(Msg.CT_STLOGIN_ACK).WriteByte(1).WriteByte(0).ToArray());
            return;
        }
        mgr.IsManager = true;
        mgr.ReadOnly = true;
        mgr.Authority = (byte)authority;
        mgr.StrId = id;
        mgr.Id = ++_state.ManagerSeq;
        _state.Managers.Add(mgr);
        mgr.Send(new PacketWriter(Msg.CT_STLOGIN_ACK).WriteByte(0).WriteByte(mgr.Authority).ToArray());
        SendManagerTopology(mgr);
    }

    private async Task<int> OpLoginAuthorityAsync(string id, string pw)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 50 || pw.Length is 0 or > 50) return 0;
        try
        {
            int authority = await _authenticator.AuthenticateAsync(id, pw, CancellationToken.None);
            return authority is >= (int)ManagerClass.All and <= (int)ManagerClass.GmLevel3 ? authority : 0;
        }
        catch (Exception ex) { _log.LogWarning(ex, "TOPLogin failed."); return 0; }
    }

    /// <summary>Send the full service-status list. C++ OnCT_SERVICESTAT_REQ.</summary>
    private void OnCT_SERVICESTAT_REQ(ManagerSession mgr) => mgr.Send(BuildServiceStat());

    /// <summary>Start/stop a configured local process; world-stop cascades manager-control
    /// off for the group. C++ OnCT_SERVICECONTROL_REQ.</summary>
    private void OnCT_SERVICECONTROL_REQ(ManagerSession mgr, PacketReader r)
    {
        if (!CheckAuthority(mgr, ManagerClass.Service)) return;

        uint serviceId = r.ReadUInt32();
        byte start = r.ReadByte();
        if (_state.FindService(serviceId) is not { } svc) return;
        ChangeProcess(svc, start != 0, success => SendControlResult(mgr, success), legacy: true);
    }

    // Only the worker batch calls this. The potentially long stop wait runs off the batch thread.
    public Task<bool> ManageProcessAsync(uint id, bool start)
    {
        if (_state.FindService(id) is not { Process: not null } svc ||
            _pendingStops.Values.Any(p => p.Service.Group.GroupId == svc.Group.GroupId &&
                (p.Service.IsWorld || svc.IsWorld))) return Task.FromResult(false);
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ChangeProcess(svc, start, success => finished.TrySetResult(success), legacy: false);
        return finished.Task;
    }

    public sealed record RestartWrite(uint ServiceId, bool Persisted);
    public sealed record ProcessEffect(bool Success, RestartWrite[] Writes);

    // Capture the write outcomes on the owner thread, before the next mailbox item can change them.
    public Task<ProcessEffect> ExecuteProcess(ServiceInstance target, bool start, Guid? identity)
    {
        if (target.Process == null || ProcessBusy(target) || !start && identity == null)
            return Task.FromResult(new ProcessEffect(false, []));
        var done = new TaskCompletionSource<ProcessEffect>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = _state.Services.Values.Where(s => s.Process != null &&
            (s == target || !start && target.IsWorld && s.Group.GroupId == target.Group.GroupId)).ToArray();
        ChangeProcess(target, start, success =>
        {
            done.TrySetResult(new(success, success ? writes.Select(s => new RestartWrite(s.Id, _state.FindService(s.Id) == s && s.RestartPersisted)).ToArray() : []));
        }, legacy: false, guarded: true, identity);
        return done.Task;
    }

    public bool Reconnect(uint id)
    {
        if (_state.FindService(id)?.Conn is not { } link) return false;
        link.Conn.Close();
        OnServerDisconnected(link.Conn, _state.FindService(id)!);
        return true;
    }

    private void ChangeProcess(ServiceInstance svc, bool start, Action<bool> complete, bool legacy, bool guarded = false, Guid? identity = null)
    {
        if (_pendingStops.ContainsKey(svc.Id)) { complete(false); return; }
        uint status = _svcCtl.GetStatus(svc) ?? svc.Status;
        switch (status)
        {
            case Proto.SvcStopped:
                if (start && _svcCtl.Start(svc))
                {
                    SetRestartIntent(svc, true);
                    SetServiceStatus(svc, Proto.SvcRunning, 0);
                    _log.LogInformation("Start service {Name}", svc.Name);
                    complete(true);
                    return;
                }
                break;
            case Proto.SvcRunning:
                if (!start)
                {
                    SetServiceStatus(svc, Proto.SvcStopPending, 0);
                    BeginStop(svc, complete, identity);
                    return;
                }
                if (!guarded && !svc.ManagerControl) { SetRestartIntent(svc, true); complete(true); return; }
                break;
            default:
                // Preserve the original CT_* acknowledgement for an unsupported process status.
                complete(legacy && Proto.AckFailed == 1);
                return;
        }
        complete(false);
    }

    /// <summary>Toggle auto-start; broadcast the new state to managers. C++ OnCT_SERVICEAUTOSTART_REQ.</summary>
    private void OnCT_SERVICEAUTOSTART_REQ(PacketReader r)
    {
        if (r.Remaining != 1) return;
        byte value = r.ReadByte();
        if (value > 1) return;
        _state.AutoStart = value == 1;
        BroadcastToManagers(new PacketWriter(Msg.CT_SERVICEAUTOSTART_ACK).WriteByte(_state.AutoStart ? (byte)1 : (byte)0).ToArray());
    }

    /// <summary>Reset per-service stats and notify connected servers. C++ OnCT_SERVICEDATACLEAR_REQ.</summary>
    private void OnCT_SERVICEDATACLEAR_REQ()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var svc in _state.Services.Values)
        {
            svc.ReceivedAt = null;
            svc.SampleGeneration = null;
            svc.RegisteredMaps = null;
            svc.LogStatistics = null;
            svc.MaxUser = 0;
            svc.StopCount = 0;
            svc.LatestStop = 0;
            svc.PickTime = 0;
            svc.ActiveUser = 0;
            if (svc.Conn is { } conn)
            {
                svc.LatestStop = now;
                svc.PickTime = now;
                conn.Send(new PacketWriter(Msg.CT_SERVICEDATACLEAR_ACK).ToArray());
            }
        }
    }

    /// <summary>Force the connector to re-dial a service by dropping any live connection. C++ OnCT_RECONNECT_REQ
    /// re-queued a CT_NEWCONNECT_REQ; here the connector loop re-dials disconnected services automatically.</summary>
    private void OnCT_RECONNECT_REQ(PacketReader r)
    {
        uint id = r.ReadUInt32();
        if (_state.FindService(id) is { Conn: { } conn }) conn.Conn.Close();
    }

    /// <summary>Game server reports live counts; update peak + push per-service data to managers.
    /// C++ OnCT_SERVICEMONITOR_REQ (received on the id CTProtocol calls CT_SERVICEMONITOR_REQ = 0x1D).</summary>
    private void OnCT_SERVICEMONITOR_REQ(ServerSession srv, PacketReader r)
    {
        if (r.Remaining < 4 * sizeof(uint)) return;
        uint tick = r.ReadUInt32();
        uint session = r.ReadUInt32();
        uint user = r.ReadUInt32();
        uint activeUser = r.ReadUInt32();

        // A queued response from a replaced socket must not refresh the new link.
        if (srv.Service is not { } svc || svc.Conn != srv) return;

        long now = Environment.TickCount64;
        svc.RecvTick = now;
        if (svc.MaxUser <= user)
        {
            svc.MaxUser = user;
            svc.PickTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }
        svc.ActiveUser = activeUser;

        uint ping = unchecked((uint)now - tick);
        svc.Sessions = session;
        svc.Users = user;
        svc.PingMs = ping;
        // A pre-CHN1 World returns only the legacy counters. Fall back for this link.
        if (svc.IsWorld && _options.ReportMapChannels && r.Remaining == 0) svc.LegacyRegistration = true;
        svc.RegisteredMaps = svc.IsWorld ? ReadRegisteredMaps(r, session, user) : null;
        svc.LogStatistics = null;
        if (svc.SvrType.Type == Proto.SVRGRP_LOG && r.Remaining == sizeof(uint) + 2 * sizeof(long)
            && r.ReadUInt32() == Proto.LogStatisticsV1)
        {
            long accepted = r.ReadInt64(), rejected = r.ReadInt64();
            if (accepted >= 0 && rejected >= 0) svc.LogStatistics = (accepted, rejected);
        }
        svc.SampleGeneration = svc.LinkGeneration;
        svc.ReceivedAt = DateTimeOffset.UtcNow;
        foreach (var m in _state.Managers)
            m.Send(BuildServiceData(svc, session, user, ping, activeUser));
    }

    // A legacy or incomplete extension cannot prove that a particular map is absent.
    private static IReadOnlyDictionary<byte, (uint Players, long Generation, byte[]? Channels)>? ReadRegisteredMaps(PacketReader r, uint sessions, uint users)
    {
        if (r.Remaining < 6) return null;
        var format = r.ReadUInt32();
        if (format is not (Proto.MapRegistrationV1 or Proto.MapChannelsV1)) return null;
        var width = sizeof(byte) + sizeof(uint) + sizeof(long) + (format == Proto.MapChannelsV1 ? 32 : 0);
        int count = r.ReadUInt16();
        if (count > 256 || count > sessions || r.Remaining != count * width) return null;
        var maps = new Dictionary<byte, (uint, long, byte[]?)>(count);
        var generations = new HashSet<long>();
        for (int i = 0; i < count; i++)
        {
            byte instance = r.ReadByte();
            uint players = r.ReadUInt32();
            long generation = r.ReadInt64();
            List<byte>? channels = null;
            if (format == Proto.MapChannelsV1)
            {
                channels = [];
                for (int offset = 0; offset < 256; offset += 8)
                {
                    var bits = r.ReadByte();
                    for (int bit = 0; bit < 8; bit++)
                        if ((bits & (1 << bit)) != 0) channels.Add((byte)(offset + bit));
                }
            }
            if (players > users || generation <= 0 || !generations.Add(generation) ||
                !maps.TryAdd(instance, (players, generation, channels?.ToArray()))) return null;
            users -= players;
        }
        return maps;
    }

    /// <summary>Send the in-memory chat-ban list. C++ OnCT_CHATBANLIST_REQ.</summary>
    private void OnCT_CHATBANLIST_REQ(ManagerSession mgr)
    {
        if (!CheckAuthority(mgr, ManagerClass.All)) return;
        var w = new PacketWriter(Msg.CT_CHATBANLIST_ACK);
        w.WriteUInt16((ushort)_state.Bans.Count);
        foreach (var b in _state.Bans.Values)
        {
            w.WriteUInt32(b.Id); w.WriteString(b.BanName); w.WriteInt64(b.Time);
            w.WriteUInt16(b.Min); w.WriteString(b.Reason); w.WriteString(b.OpName);
        }
        mgr.Send(w.ToArray());
    }

    /// <summary>Delete one (or all, id=0) chat-ban entries. C++ OnCT_CHATBANLISTDEL_REQ.</summary>
    private void OnCT_CHATBANLISTDEL_REQ(ManagerSession mgr, PacketReader r)
    {
        if (!CheckAuthority(mgr, ManagerClass.All)) return;
        uint id = r.ReadUInt32();
        if (id == 0) _state.Bans.Clear();
        else _state.Bans.Remove(id);
    }

    // ===== builders (Sender.cpp) =====

    private static byte[] BuildOpLoginAck(byte ret, byte authority, uint id) =>
        new PacketWriter(Msg.CT_OPLOGIN_ACK).WriteByte(ret).WriteByte(authority).WriteUInt32(id).ToArray();

    private byte[] BuildGroupList()
    {
        var w = new PacketWriter(Msg.CT_GROUPLIST_ACK).WriteUInt32((uint)_state.Groups.Count);
        foreach (var g in _state.Groups.Values) { w.WriteByte(g.GroupId); w.WriteString(g.Name); }
        return w.ToArray();
    }

    private byte[] BuildMachineList()
    {
        var w = new PacketWriter(Msg.CT_MACHINELIST_ACK).WriteUInt32((uint)_state.Machines.Count);
        foreach (var m in _state.Machines.Values) { w.WriteByte(m.MachineId); w.WriteString(m.Name); }
        return w.ToArray();
    }

    private byte[] BuildSvrTypeList()
    {
        var w = new PacketWriter(Msg.CT_SVRTYPELIST_ACK).WriteUInt32((uint)_state.SvrTypes.Count);
        foreach (var t in _state.SvrTypes.Values) { w.WriteByte(t.Type); w.WriteString(t.Name); }
        return w.ToArray();
    }

    private byte[] BuildServiceStat()
    {
        var w = new PacketWriter(Msg.CT_SERVICESTAT_ACK).WriteUInt32((uint)_state.Services.Count);
        foreach (var s in _state.Services.Values)
        {
            w.WriteByte(s.Group.GroupId); w.WriteByte(s.SvrType.Type); w.WriteByte(s.ServerId);
            w.WriteString(s.Name); w.WriteByte(s.Machine.MachineId); w.WriteUInt32(s.Status);
        }
        return w.ToArray();
    }

    /// <summary>CT_SERVICEDATA_ACK — per Sender.cpp field order.</summary>
    private static byte[] BuildServiceData(ServiceInstance svc, uint session, uint curUser, uint ping, uint activeUser)
    {
        var w = new PacketWriter(Msg.CT_SERVICEDATA_ACK);
        w.WriteUInt32(svc.Id);
        w.WriteUInt32(session);
        w.WriteUInt32(curUser);
        w.WriteUInt32(svc.MaxUser);
        w.WriteUInt32(ping);
        w.WriteInt64(svc.PickTime);
        w.WriteUInt32(svc.StopCount);
        w.WriteInt64(svc.LatestStop);
        w.WriteUInt32(activeUser);
        return w.ToArray();
    }
}
