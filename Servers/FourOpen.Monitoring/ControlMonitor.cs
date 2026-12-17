using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Extensions.Logging;
using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core.Security;

namespace FourOpen.Monitoring;

public sealed class MonitorOptions
{
    // An absent section leaves standalone deployments on their original public ports only.
    public string Protocol { get; set; } = "CT";
    public string Service { get; set; } = "";
    public int Port { get; set; }
    public PeerTlsServerOptions Tls { get; set; } = new();
    public string? LogHost { get; set; }
    public byte ServiceType { get; set; }
}

public readonly record struct Reading(uint Connections, long? Accepted = null, long Rejected = 0);

public static class ControlMonitor
{
    public static async Task RunAsync(MonitorOptions options, Func<Reading> read,
        Func<CancellationToken, Task> serve, ILogger logger, CancellationToken token)
    {
        if (options.Port == 0) { await serve(token); return; }
        if (options.Port is < 1 or > 65535 || options.Tls.Peers.Any(p => p.Role != PeerRole.Control))
            throw new InvalidOperationException("Monitoring requires an internal port and only Control peers.");
        if (options.Protocol is not ("CT" or "4Open") ||
            options.Protocol == "4Open" && !Communication.Names.Valid(options.Service))
            throw new InvalidOperationException("Set Monitoring:Protocol and Monitoring:Service.");
        using var auth = new TlsPeerAuthenticator(options.Tls);
        using var listener = new TcpListener(IPAddress.Any, options.Port);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        listener.Start(8);
        var work = serve(lifetime.Token);
        var monitors = Enumerable.Range(0, 4).Select(_ => Accept(listener, auth, options, read, logger, lifetime.Token)).ToList();
        if (!string.IsNullOrWhiteSpace(options.LogHost))
            monitors.Add(SendCounts(options, read, logger, lifetime.Token));
        monitors.Add(work);
        await Task.WhenAny(monitors);
        await lifetime.CancelAsync();
        try { await Task.WhenAll(monitors); }
        catch (OperationCanceledException) when (token.IsCancellationRequested || work.IsCompletedSuccessfully) { }
    }

    private static async Task Accept(TcpListener listener, TlsPeerAuthenticator auth, MonitorOptions options,
        Func<Reading> read, ILogger logger, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            using var socket = await listener.AcceptSocketAsync(token);
            try
            {
                var peer = await auth.AuthenticateAsync(socket, token);
                await using var stream = peer.Stream;
                if (peer.Identity.Role != PeerRole.Control) continue;
                if (options.Protocol == "CT") await Respond(stream, read, token);
                else await Communication.MonitorProtocol.Respond(stream, options.Service, () =>
                {
                    var r = read();
                    return new(r.Connections, r.Accepted, r.Rejected);
                }, token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException)
            {
                if (!token.IsCancellationRequested)
                    logger.LogDebug("Control link ended ({Reason})", ex.GetType().Name);
            }
        }
    }

    // Only the authenticated monitor channel understands CT frames. No process or game commands.
    private static async Task Respond(Stream stream, Func<Reading> read, CancellationToken token)
    {
        byte[] frame = new byte[PacketHeader.Size + sizeof(uint)];
        bool registered = false;
        while (true)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            await stream.ReadExactlyAsync(frame.AsMemory(0, PacketHeader.Size), deadline.Token);
            int size = PacketHeader.ReadSize(frame);
            ushort id = PacketHeader.ReadId(frame);
            if (!registered)
            {
                if (id != Msg.CT_CTRLSVR_REQ || size != PacketHeader.Size) return;
                registered = true;
                continue;
            }
            if (id == Msg.CT_SERVICEDATACLEAR_ACK && size == PacketHeader.Size) continue;
            if (size != frame.Length || id != Msg.CT_SERVICEMONITOR_ACK) return;
            await stream.ReadExactlyAsync(frame.AsMemory(PacketHeader.Size), deadline.Token);
            var counts = read();
            var response = new PacketWriter(Msg.CT_SERVICEMONITOR_REQ)
                .WriteUInt32(new PacketReader(frame).ReadUInt32())
                .WriteUInt32(counts.Connections).WriteUInt32(0).WriteUInt32(0);
            if (counts.Accepted is long accepted)
                response.WriteUInt32(Proto.LogStatisticsV1).WriteInt64(accepted).WriteInt64(counts.Rejected);
            await stream.WriteAsync(response.ToArray(), deadline.Token);
        }
    }

    // Aggregate counts only. DNS or UDP failure must not block client traffic.
    private static async Task SendCounts(MonitorOptions options, Func<Reading> read, ILogger logger, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        do
        {
            try
            {
                var packet = new byte[9];
                "4OL1"u8.CopyTo(packet);
                packet[4] = options.ServiceType;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(5), read().Connections);
                await udp.SendAsync(packet, options.LogHost, 4716, token);
            }
            catch (SocketException ex)
            {
                logger.LogDebug("TLog delivery failed ({Reason})", ex.SocketErrorCode);
            }
        } while (await timer.WaitForNextTickAsync(token));
    }
}
