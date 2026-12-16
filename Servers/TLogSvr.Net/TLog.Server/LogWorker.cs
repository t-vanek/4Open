using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using FourOpen.Monitoring;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using FourOpen.Orchestrator.Protocol;

namespace TLog.Server;

public readonly record struct LogEvent(uint Source, uint Code, uint? Connections)
{
    public static LogEvent? Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 9 && bytes[..4].SequenceEqual("4OL1"u8) &&
            bytes[4] is Proto.SVRGRP_LOGINSVR or Proto.SVRGRP_PATCHSVR)
            return new(bytes[4], 0, BinaryPrimitives.ReadUInt32LittleEndian(bytes[5..]));

        // Original Windows x86 LP_LOG (LogPacket.h). Only project numeric fields.
        // UDP header = 36 bytes, fixed LOG_DATA prefix = 504 bytes, blob <= 512.
        if (bytes.Length is < 540 or > 1052 || BinaryPrimitives.ReadUInt16LittleEndian(bytes) != bytes.Length ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]) != 0) return null;
        return new(BinaryPrimitives.ReadUInt32LittleEndian(bytes[52..]),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[72..]), null);
    }
}

public sealed class LogWorker(IOptions<MonitorOptions> options, ILogger<LogWorker> log) : BackgroundService
{
    private long _accepted, _rejected;

    protected override Task ExecuteAsync(CancellationToken token) =>
        ControlMonitor.RunAsync(options.Value,
            () => new(0, Interlocked.Read(ref _accepted), Interlocked.Read(ref _rejected)), Receive, log, token);

    private async Task Receive(CancellationToken token)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 4716));
        while (!token.IsCancellationRequested)
        {
            var datagram = await udp.ReceiveAsync(token);
            if (LogEvent.Parse(datagram.Buffer) is not { } entry)
            {
                Interlocked.Increment(ref _rejected);
                continue;
            }
            Interlocked.Increment(ref _accepted);
            if (entry.Connections is uint count)
                log.LogInformation("Service {ServiceType} has {Connections} client connections", entry.Source, count);
            else
                log.LogInformation("Server {ServerId} reported action {Action}", entry.Source, entry.Code);
        }
    }
}
