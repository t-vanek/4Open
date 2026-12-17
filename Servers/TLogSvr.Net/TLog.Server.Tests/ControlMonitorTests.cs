using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FourOpen.Monitoring;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core.Security;
using Xunit;

namespace TLog.Server.Tests;

public sealed class ControlMonitorTests
{
    [Fact]
    public void WorldMapSnapshotRequiresCompleteChannelsAndDistinctGenerations()
    {
        var route = new MonitorClient { Type = "World" };
        byte[] Snapshot(long generation)
        {
            var writer = new PacketWriter(Msg.CT_SERVICEMONITOR_REQ)
                .WriteUInt32(78).WriteUInt32(2).WriteUInt32(5).WriteUInt32(4)
                .WriteUInt32(Proto.MapChannelsV1).WriteUInt16(2);
            foreach (byte id in new byte[] { 1, 2 })
            {
                writer.WriteByte(id).WriteUInt32(id).WriteInt64(id == 1 ? 8 : generation);
                writer.WriteByte((byte)(id == 1 ? 6 : 24));
                for (int i = 1; i < 32; i++) writer.WriteByte(0);
            }
            return writer.ToArray();
        }
        var frame = Snapshot(9);
        var report = route.Decode(frame, 78);
        Assert.Equal(new byte[] { 3, 4 }, report.Maps![1].Channels);
        Assert.Equal(9, report.Maps[1].Generation);
        Assert.Throws<IOException>(() => route.Decode(frame, 79));
        Assert.Throws<IOException>(() => route.Decode(frame[..^1], 78));
        Assert.Throws<IOException>(() => route.Decode(Snapshot(8), 78));
    }

    [Fact]
    public void ReadOnlyNumericFieldsFromLegacyLoginAndPatchDatagrams()
    {
        byte[] packet = new byte[540];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, 540);
        packet[52] = 15;
        packet[72] = 36;
        Assert.Equal(new LogEvent(15, 36, null), LogEvent.Parse(packet));
        Assert.Null(LogEvent.Parse(packet[..539]));
        packet[2] = 1;
        Assert.Null(LogEvent.Parse(packet));
        Assert.Null(LogEvent.Parse([]));
        Assert.Null(LogEvent.Parse("4OL1\x03\0\0\0\0"u8));
        Assert.Equal(new LogEvent(5, 0, 2), LogEvent.Parse("4OL1\x05\x02\0\0\0"u8));
    }

    private static int Port()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string Cert(string path, bool server)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, true));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllBytes(path, cert.Export(X509ContentType.Pfx));
        return cert.GetCertHashString(HashAlgorithmName.SHA256);
    }

    [Theory]
    [InlineData("CT")]
    [InlineData("4Open")]
    public async Task AgentReadsIdenticalStatisticsOverSelectedProtocol(string protocol)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var server = Path.Combine(dir.FullName, "server.pfx");
            var client = Path.Combine(dir.FullName, "agent.pfx");
            var options = new MonitorOptions { Port = Port(), Protocol = protocol, Service = "log-01", Tls = new()
            {
                CertificatePath = server, Peers = [new() { Role = PeerRole.Control, Sha256 = Cert(client, false) }]
            } };
            var route = new MonitorClient { Host = "127.0.0.1", Port = options.Port, Protocol = protocol, Tls = new()
            {
                CertificatePath = client, ServerName = "localhost", ServerSha256 = Cert(server, true)
            } };
            var service = ControlMonitor.RunAsync(options, () => new(5, 123, 4), token => Task.Delay(-1, token),
                NullLogger.Instance, limit.Token);
            try
            {
                var response = await route.Read("log-01", limit.Token);
                Assert.Equal(new FourOpen.Communication.Metrics(5, 123, 4), response);
                if (protocol == "4Open")
                    await Assert.ThrowsAnyAsync<IOException>(() => route.Read("wrong", limit.Token));
            }
            finally
            {
                await limit.CancelAsync();
                await service;
            }
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AuthenticatedPollReturnsCountsAndSurvivesInvalidPeer(bool collector)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var server = Path.Combine(dir.FullName, "server.pfx");
            var client = Path.Combine(dir.FullName, "control.pfx");
            var options = new MonitorOptions { Port = Port(), Tls = new()
            {
                CertificatePath = server, Peers = [new() { Role = PeerRole.Control, Sha256 = Cert(client, false) }]
            } };
            var tls = new PeerTlsClientOptions
            {
                CertificatePath = client, ServerName = "localhost", ServerSha256 = Cert(server, true)
            };
            using var worker = new LogWorker(Options.Create(options), NullLogger<LogWorker>.Instance);
            if (collector) await worker.StartAsync(ct);
            var task = collector ? worker.ExecuteTask! : ControlMonitor.RunAsync(options, () => new(23),
                token => Task.Delay(-1, token), NullLogger.Instance, ct);
            try
            {
                using var bad = new TcpClient();
                while (!task.IsCompleted)
                {
                    try { await bad.ConnectAsync(IPAddress.Loopback, options.Port, ct); break; }
                    catch (SocketException) { await Task.Delay(20, ct); }
                }
                if (task.IsCompleted) await task;
                await bad.GetStream().WriteAsync(new byte[64], ct);
                Assert.Equal(0, await bad.GetStream().ReadAsync(new byte[1], ct));
                using var socket = new TcpClient();
                await socket.ConnectAsync(IPAddress.Loopback, options.Port, ct);
                await using var stream = await PeerTls.ConnectAsync(socket.Client, tls, ct);
                await stream.WriteAsync(new PacketWriter(Msg.CT_CTRLSVR_REQ).ToArray(), ct);
                using var udp = new UdpClient();
                if (collector)
                {
                    var endpoint = new IPEndPoint(IPAddress.Loopback, 4716);
                    await udp.SendAsync("4OL1\x02\x01\0\0\0"u8.ToArray(), endpoint, ct);
                    await udp.SendAsync(new byte[2], endpoint, ct);
                }
                while (true)
                {
                    await stream.WriteAsync(new PacketWriter(Msg.CT_SERVICEMONITOR_ACK).WriteUInt32(123).ToArray(), ct);
                    byte[] frame = new byte[PacketHeader.Size + 16 + (collector ? 20 : 0)];
                    await stream.ReadExactlyAsync(frame, ct);
                    var reply = new PacketReader(frame);
                    Assert.Equal(Msg.CT_SERVICEMONITOR_REQ, reply.Id);
                    Assert.Equal(123u, reply.ReadUInt32());
                    Assert.Equal(collector ? 0u : 23u, reply.ReadUInt32());
                    Assert.Equal(0u, reply.ReadUInt32());
                    Assert.Equal(0u, reply.ReadUInt32());
                    if (!collector) break;
                    Assert.Equal(Proto.LogStatisticsV1, reply.ReadUInt32());
                    if (reply.ReadInt64() == 1 && reply.ReadInt64() == 1) break;
                    await Task.Delay(20, ct);
                }
                await stream.WriteAsync(new PacketWriter(Msg.CT_OPLOGIN_REQ).ToArray(), ct);
                Assert.Equal(0, await stream.ReadAsync(new byte[1], ct));
            }
            finally
            {
                await timeout.CancelAsync();
                if (collector) await worker.StopAsync(default);
                else await task;
            }
        }
        finally { dir.Delete(true); }
    }
}
