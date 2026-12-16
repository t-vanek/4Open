using System.Collections.Immutable;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.Client;

// Only the receive loop mutates this accumulator. Readers see immutable snapshots.
internal sealed class ClusterState : IRequestHandler<GetServicesRequest, ServiceListResponse>
{
    private ImmutableDictionary<byte, string>? _groups, _machines, _types;
    private ImmutableDictionary<ServiceId, ServiceInfo>? _services;
    private ImmutableDictionary<ServiceId, ServiceSample> _samples = ImmutableDictionary<ServiceId, ServiceSample>.Empty;
    private ImmutableDictionary<byte, MachineSample> _platform = ImmutableDictionary<byte, MachineSample>.Empty;
    private DateTimeOffset _statusAt;
    private bool? _auto;
    private long _revision;

    public ushort RequestId => Msg.CT_SERVICESTAT_REQ;
    public ushort ResponseId => Msg.CT_SERVICESTAT_ACK;
    public AdminRole RequiredRole => AdminRole.GmLevel3;
    public ReadOnlyMemory<byte> Encode(GetServicesRequest request) => ReadOnlyMemory<byte>.Empty;

    public void Register(ControlHandlers handlers)
    {
        handlers.RegisterQuery(this);
        handlers.RegisterEvent(Msg.CT_GROUPLIST_ACK, Groups);
        handlers.RegisterEvent(Msg.CT_MACHINELIST_ACK, Machines);
        handlers.RegisterEvent(Msg.CT_SVRTYPELIST_ACK, Types);
        handlers.RegisterEvent(Msg.CT_SERVICEAUTOSTART_ACK, AutoStart);
        handlers.RegisterEvent(Msg.CT_SERVICECHANGE_ACK, Status);
        handlers.RegisterEvent(Msg.CT_SERVICEDATA_ACK, ServiceData);
        handlers.RegisterEvent(Msg.CT_PLATFORM_ACK, Platform);
    }

    private SnapshotChanged? Groups(ReadOnlySpan<byte> payload)
    {
        _groups = Names(payload);
        return TopologyChanged();
    }

    private SnapshotChanged? Types(ReadOnlySpan<byte> payload)
    {
        _types = Names(payload);
        return TopologyChanged();
    }

    private SnapshotChanged? Machines(ReadOnlySpan<byte> payload)
    {
        _machines = Names(payload);
        _platform = _platform.RemoveRange(_platform.Keys.Except(_machines.Keys));
        return TopologyChanged();
    }

    private SnapshotChanged? TopologyChanged() => Snapshot() is { } state ? new(state) : null;

    private AutoStartChanged? AutoStart(ReadOnlySpan<byte> payload)
    {
        var reader = new Body(payload);
        var flag = reader.Byte();
        reader.Finish();
        if (flag > 1) throw new InvalidDataException("Invalid auto-start flag.");
        _auto = flag == 1;
        return Snapshot() is { } state ? new(state, _auto.Value) : null;
    }

    public ServiceListResponse? Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new Body(payload);
        _services = Services(ref reader);
        _samples = _samples.RemoveRange(_samples.Keys.Except(_services.Keys));
        _statusAt = DateTimeOffset.UtcNow;
        return Snapshot() is { } state ? new(state) : null;
    }

    private ServiceStatusChanged? Status(ReadOnlySpan<byte> payload)
    {
        var reader = new Body(payload);
        var id = new ServiceId(reader.UInt());
        var status = reader.UInt();
        reader.Finish();
        if (_services is null || !_services.TryGetValue(id, out var service)) return null;
        _services = _services.SetItem(id, service with { StatusCode = status });
        return Snapshot() is { } state ? new(state, id, service.Status, (ServiceStatus)status) : null;
    }

    private ServiceSampleReceived? ServiceData(ReadOnlySpan<byte> payload)
    {
        var reader = new Body(payload);
        var now = DateTimeOffset.UtcNow;
        var key = new ServiceId(reader.UInt());
        var sessions = reader.UInt();
        var users = reader.UInt();
        var peak = reader.UInt();
        var ping = reader.UInt();
        var peakTime = reader.Time();
        var stops = reader.UInt();
        var stopTime = reader.Time();
        var active = reader.UInt();
        reader.Finish();
        if (_services is not null && !_services.ContainsKey(key)) return null;
        // The smallest service record occupies 12 bytes on the wire.
        if (_services is null && _samples.Count >= PacketHeader.MaxPacketSize / 12 && !_samples.ContainsKey(key))
            throw new InvalidDataException("Too many pending samples.");
        _samples = _samples.SetItem(key, new(sessions, users, active, peak, peakTime, ping, stops, stopTime, now));
        return Snapshot() is { } state ? new(state, key, _samples[key]) : null;
    }

    private MachineSampleReceived? Platform(ReadOnlySpan<byte> payload)
    {
        var reader = new Body(payload);
        var machine = reader.Byte();
        var sample = new MachineSample(reader.UInt(), reader.UInt(), reader.Network(), DateTimeOffset.UtcNow);
        reader.Finish();
        if (_machines is not null && !_machines.ContainsKey(machine)) return null;
        _platform = _platform.SetItem(machine, sample);
        return Snapshot() is { } state ? new(state, machine, sample) : null;
    }

    private ClusterSnapshot? Snapshot()
    {
        if (_groups is null || _machines is null || _types is null || _services is null || _auto is null)
            return null;
        return new(++_revision, _statusAt, _auto.Value, _groups, _machines, _types, _services, _samples, _platform);
    }

    private static ImmutableDictionary<byte, string> Names(ReadOnlySpan<byte> payload)
    {
        var reader = new Body(payload);
        var names = ImmutableDictionary.CreateBuilder<byte, string>();
        for (var count = reader.UInt(); count > 0; count--)
            if (!names.TryAdd(reader.Byte(), reader.Text())) throw new InvalidDataException("Duplicate topology ID.");
        reader.Finish();
        return names.ToImmutable();
    }

    private static ImmutableDictionary<ServiceId, ServiceInfo> Services(ref Body reader)
    {
        var services = ImmutableDictionary.CreateBuilder<ServiceId, ServiceInfo>();
        for (var count = reader.UInt(); count > 0; count--)
        {
            var group = reader.Byte();
            var type = reader.Byte();
            var instance = reader.Byte();
            var id = new ServiceId(Proto.MakeSvrId(group, type, instance));
            var name = reader.Text();
            if (!services.TryAdd(id, new ServiceInfo(id, group, type, instance, reader.Byte(), name, reader.UInt())))
                throw new InvalidDataException("Duplicate service ID.");
        }
        reader.Finish();
        return services.ToImmutable();
    }
}
