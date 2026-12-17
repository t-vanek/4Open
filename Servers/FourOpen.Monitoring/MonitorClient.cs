using System.Net.Sockets;
using System.Security.Cryptography;
using FourOpen.Communication;
using FourOpen.Orchestrator.Core.Security;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Monitoring;

public sealed class MonitorClient
{
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string Protocol { get; set; } = "";
    public string? Type { get; set; }
    public PeerTlsClientOptions Tls { get; set; } = new();

    public async Task<Metrics> Read(string service, CancellationToken token)
    {
        if (!Names.Valid(service) || Port is < 1 or > 65535 || Protocol is not ("CT" or "4Open"))
            throw new InvalidOperationException("Invalid monitor route");
        using var socket = new TcpClient();
        await socket.ConnectAsync(Host, Port, token);
        await using var stream = await PeerTls.ConnectAsync(socket.Client, Tls, token);
        if (Protocol == "4Open") return await MonitorProtocol.Query(stream, service, token);

        uint nonce = (uint)RandomNumberGenerator.GetInt32(int.MaxValue);
        await stream.WriteAsync(new PacketWriter(Msg.CT_CTRLSVR_REQ).ToArray(), token);
        var query = new PacketWriter(Msg.CT_SERVICEMONITOR_ACK).WriteUInt32(nonce);
        if (Type == "World") query.WriteUInt32(Proto.MapChannelsV1);
        await stream.WriteAsync(query.ToArray(), token);
        var header = new byte[PacketHeader.Size];
        await stream.ReadExactlyAsync(header, token);
        var size = PacketHeader.ReadSize(header);
        if (size is < PacketHeader.Size + 16 or > 12000 || PacketHeader.ReadId(header) != Msg.CT_SERVICEMONITOR_REQ)
            throw new IOException("Unexpected monitor frame");
        var frame = new byte[size];
        header.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(PacketHeader.Size), token);
        return Decode(frame, nonce);
    }

    public Metrics Decode(byte[] frame, uint nonce)
    {
        if (frame.Length < PacketHeader.Size + 16 || PacketHeader.ReadSize(frame) != frame.Length ||
            PacketHeader.ReadId(frame) != Msg.CT_SERVICEMONITOR_REQ) throw new IOException("Invalid CT reply");
        var reader = new PacketReader(frame);
        if (reader.ReadUInt32() != nonce) throw new IOException("Unexpected monitor nonce");
        uint connections = reader.ReadUInt32(), players = reader.ReadUInt32(), active = reader.ReadUInt32();
        if (Type is not ("World" or "Map"))
        {
            if (reader.Remaining == 0) return new(connections);
            if (reader.Remaining != 20 || reader.ReadUInt32() != Proto.LogStatisticsV1) throw new IOException("Unknown statistics");
            long accepted = reader.ReadInt64(), rejected = reader.ReadInt64();
            if (accepted < 0 || rejected < 0) throw new IOException("Negative counter");
            return new(connections, accepted, rejected);
        }
        var result = new Metrics(connections, Players: players, ActiveUsers: active);
        if (reader.Remaining == 0) return result;
        if (Type != "World" || reader.Remaining < 6 || reader.ReadUInt32() != Proto.MapChannelsV1)
            throw new IOException("Missing channel registry");
        var count = reader.ReadUInt16();
        if (count > connections || count > 255 || reader.Remaining != count * 45) throw new IOException("Invalid registry");
        var maps = new Dictionary<byte, MapRegistration>();
        var generations = new HashSet<long>();
        for (int i = 0; i < count; i++)
        {
            var id = reader.ReadByte();
            var users = reader.ReadUInt32();
            var generation = reader.ReadInt64();
            var channels = new List<byte>();
            for (int offset = 0; offset < 256; offset += 8)
            {
                byte bits = reader.ReadByte();
                for (int bit = 0; bit < 8; bit++)
                    if ((bits & (1 << bit)) != 0) channels.Add((byte)(offset + bit));
            }
            if (id == 0 || users > players || generation <= 0 || !generations.Add(generation) ||
                !maps.TryAdd(id, new(id, users, generation, channels.ToArray()))) throw new IOException("Invalid registration");
            players -= users;
        }
        return result with { Maps = maps.Values.ToArray() };
    }
}
