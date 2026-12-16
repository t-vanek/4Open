using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using FourOpen.Agent.Contracts;

namespace FourOpen.Agent.Worker;

// One bounded, independent collection at a time. A slow filesystem cannot hold up service reports.
internal sealed class InfrastructureMonitor(string? journalDirectory)
{
    private Task? _poll;
    private volatile Sample? _latest;
    private sealed record Sample(long Started, InfrastructureReading Reading);
    private Cpu? _cpu;
    private Network? _network;
    internal readonly record struct Cpu(long Total, long Idle);
    internal readonly record struct Network(long At, Dictionary<string, (long Received, long Sent)> Interfaces);

    internal void StartPoll()
    {
        if (_poll is { IsCompleted: false }) return;
        _poll = Task.Run(() =>
        {
            var start = Stopwatch.GetTimestamp();
            try { _latest = new(start, Collect()); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { _latest = null; }
        });
    }

    internal InfrastructureReading? Latest()
    {
        if (_latest is not { } sample) return null;
        var age = Stopwatch.GetElapsedTime(sample.Started).TotalMilliseconds;
        return age >= AgentProtocol.FreshMs ? null : sample.Reading with { AgeMs = (int)age };
    }

    private static T? Optional<T>(Func<T> read) where T : struct
    {
        try { return read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or FormatException or OverflowException or ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception) { return null; }
    }

    internal InfrastructureReading Collect()
    {
        var cpu = Optional(ReadCpu);
        var usage = Usage(_cpu, cpu);
        _cpu = cpu;
        var net = Optional(ReadNetwork);
        var rates = Rates(_network, net);
        _network = net;
        var memory = Optional(ReadMemory);
        var disk = Optional(() =>
        {
            var folder = string.IsNullOrEmpty(journalDirectory) ? AppContext.BaseDirectory : journalDirectory;
            var volume = new DriveInfo(Path.GetFullPath(folder));
            return Capacity(volume.TotalSize, volume.AvailableFreeSpace);
        });
        return new(OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsWindows() ? "Windows" : "Other",
            Environment.OSVersion.Version.ToString(), RuntimeInformation.OSArchitecture.ToString(),
            Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") is "true" or "1" || File.Exists("/.dockerenv"),
            Environment.ProcessorCount, Environment.TickCount64 / 1000, usage,
            memory?.Total, memory?.Available, disk?.Total, disk?.Available, rates?.Received, rates?.Sent, 0);
    }

    internal static double? Usage(Cpu? previous, Cpu? current)
    {
        if (previous is not { } a || current is not { } b) return null;
        var total = b.Total - a.Total;
        var idle = b.Idle - a.Idle;
        return total <= 0 || idle < 0 || idle > total ? null : Math.Round(100d * (total - idle) / total, 2);
    }

    private static Cpu ReadCpu()
    {
        if (OperatingSystem.IsWindows() && GetSystemTimes(out long idle, out long kernel, out long user))
            return new(checked(kernel + user), idle);
        if (!OperatingSystem.IsLinux()) throw new NotSupportedException();
        return LinuxCpu(File.ReadLines("/proc/stat").First());
    }

    internal static Cpu LinuxCpu(string line)
    {
        // guest and guest_nice are already counted in user and nice. Treat iowait as idle.
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 6 || parts[0] != "cpu") throw new FormatException();
        var values = parts.Skip(1).Take(8).Select(n => long.Parse(n, CultureInfo.InvariantCulture)).ToArray();
        return new(values.Sum(), checked(values[3] + values[4]));
    }

    private static (long Total, long Available) Capacity(long total, long available) =>
        total > 0 && available >= 0 && available <= total ? (total, available) : throw new FormatException();

    private static (long Total, long Available) ReadMemory()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (GlobalMemoryStatusEx(ref status)) return Capacity(status.Total, status.Available);
        }
        if (!OperatingSystem.IsLinux()) throw new NotSupportedException();
        return LinuxMemory(File.ReadLines("/proc/meminfo"));
    }

    internal static (long Total, long Available) LinuxMemory(IEnumerable<string> lines)
    {
        long total = 0, available = -1;
        foreach (var line in lines)
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 3 || fields[2] != "kB") continue;
            if (fields[0] == "MemTotal:") total = checked(long.Parse(fields[1], CultureInfo.InvariantCulture) * 1024);
            if (fields[0] == "MemAvailable:") available = checked(long.Parse(fields[1], CultureInfo.InvariantCulture) * 1024);
        }
        return Capacity(total, available);
    }

    private static Network ReadNetwork()
    {
        var snapshot = new Network(Stopwatch.GetTimestamp(), []);
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                adapter.OperationalStatus != OperationalStatus.Up) continue;
            var stats = adapter.GetIPStatistics();
            snapshot.Interfaces.Add(adapter.Id, (stats.BytesReceived, stats.BytesSent));
        }
        return snapshot;
    }

    internal static (long Received, long Sent)? Rates(Network? previousValue, Network? currentValue)
    {
        if (currentValue is not { } current || previousValue is not { } previous || current.Interfaces.Count == 0 ||
            previous.Interfaces.Count != current.Interfaces.Count) return null;
        var elapsed = Stopwatch.GetElapsedTime(previous.At, current.At).TotalSeconds;
        if (elapsed is < 0.1 or > 5) return null;
        long received = 0, sent = 0;
        foreach (var (id, value) in current.Interfaces)
        {
            if (!previous.Interfaces.TryGetValue(id, out var before) ||
                value.Received < before.Received || value.Sent < before.Sent) return null;
            received += value.Received - before.Received;
            sent += value.Sent - before.Sent;
        }
        return ((long)(received / elapsed), (long)(sent / elapsed));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public long Total, Available, PageFile, AvailablePageFile, Virtual, AvailableVirtual, Extended;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}
