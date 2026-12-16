using System.Diagnostics;
using FourOpen.Agent.Contracts;
using FourOpen.Agent.Worker;
using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.AspNetCore.SignalR;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed partial class AgentTests
{
    private static InfrastructureReading Reading => new("Linux", "6.1.0", "X64", true, 4, 3600, 25.5,
        8192, 1024, 40000, 0, 5000, 8000, 1200);

    [Fact]
    public void InfrastructureExpiresIndependentlyAndCannotCrossReportsOrConnections()
    {
        var registry = new AgentSessions(_options, _time);
        registry.Update(Binding(), true);
        AgentSession Open(string id) => registry.Open(Hello, Guid.NewGuid(), id, "pin", DateTimeOffset.MaxValue, () => { });
        var session = Open("a");
        Assert.True(session.AcceptInfrastructure);
        var first = Frame(session, 1) with { Infrastructure = Reading };
        registry.Report("a", first);
        var sample = registry.CaptureInstance().Infrastructure!;
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMilliseconds(-1200), sample.MeasuredAtUtc);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMilliseconds(3800), sample.ExpiresAtUtc);
        Assert.Equal(0L, sample.FreeVolumeBytes);
        Assert.Equal(25.5, sample.CpuPercent);
        _time.Millis = 3799;
        Assert.NotNull(registry.CaptureInstance().Infrastructure);
        _time.Millis = 3800;
        Assert.Null(registry.CaptureInstance().Infrastructure);
        Assert.Equal(AgentLink.Live, registry.Read().Link);
        registry.Report("a", first with { Sequence = 2 });
        registry.Report("a", Frame(session, 3));
        Assert.Null(registry.CaptureInstance().Infrastructure);
        registry.Report("a", first with { Sequence = 4 });
        registry.Close("a");
        Assert.Null(registry.CaptureInstance().Infrastructure);
        Open("b");
        Assert.Throws<HubException>(() => registry.Report("b", first));
        Assert.Null(registry.CaptureInstance().Infrastructure);
    }

    [Fact]
    public void InvalidMachineSampleCannotAdvanceSequenceOrRenewSession()
    {
        var registry = new AgentSessions(_options, _time);
        registry.Update(Binding(), true);
        var session = registry.Open(Hello, Guid.NewGuid(), "a", "pin", DateTimeOffset.MaxValue, () => { });
        registry.Report("a", Frame(session, 1));
        _time.Millis = 4000;
        foreach (var invalid in new[] {
            Reading with { Platform = "unexpected" }, Reading with { SystemVersion = "oops" },
            Reading with { Architecture = "0" }, Reading with { AvailableProcessors = 0 },
            Reading with { UptimeSeconds = -1 }, Reading with { CpuPercent = double.NaN },
            Reading with { CpuPercent = 100.1 }, Reading with { TotalMemoryBytes = 2 },
            Reading with { AvailableMemoryBytes = null }, Reading with { FreeVolumeBytes = 50000 },
            Reading with { ReceiveBytesPerSecond = -1 }, Reading with { SendBytesPerSecond = null },
            Reading with { AgeMs = -1 }, Reading with { AgeMs = 5000 } })
            Assert.Throws<HubException>(() => registry.Report("a", Frame(session, 2) with { Infrastructure = invalid }));
        _time.Millis = 5100;
        Assert.Equal(AgentLink.Delayed, registry.Read().Link);
        registry.Report("a", Frame(session, 2) with { Infrastructure = Reading with { CpuPercent = null } });
        Assert.NotNull(registry.CaptureInstance().Infrastructure);
    }

    [Fact]
    public void CpuAndMemoryExcludeGuestDoubleCountingAndUseAvailableBytes()
    {
        var before = InfrastructureMonitor.LinuxCpu("cpu  10 0 10 60 20 0 0 0 10 0");
        var after = InfrastructureMonitor.LinuxCpu("cpu  30 0 20 120 30 0 0 0 25 0");
        Assert.Null(InfrastructureMonitor.Usage(null, before));
        Assert.Equal(30d, InfrastructureMonitor.Usage(before, after));
        Assert.Null(InfrastructureMonitor.Usage(after, before));
        Assert.Null(InfrastructureMonitor.Usage(after, after));
        Assert.Equal((8192L, 2048L), InfrastructureMonitor.LinuxMemory(
            ["MemTotal: 8 kB", "MemFree: 1 kB", "MemAvailable:  2 kB"]));
        Assert.Throws<FormatException>(() => InfrastructureMonitor.LinuxMemory(["MemTotal: 8 kB"]));
    }

    [Fact]
    public void RatesRequireTwoComparableSamplesAndNoCounterReset()
    {
        InfrastructureMonitor.Network before = new(0, new() { ["local"] = (10, 50) });
        InfrastructureMonitor.Network after = new(Stopwatch.Frequency * 2, new() { ["local"] = (70, 90) });
        Assert.Equal((30L, 20L), InfrastructureMonitor.Rates(before, after));
        Assert.Null(InfrastructureMonitor.Rates(null, after));
        Assert.Null(InfrastructureMonitor.Rates(before, after with { At = 0 }));
        Assert.Null(InfrastructureMonitor.Rates(before, after with { Interfaces = new() { ["other"] = (70, 90) } }));
        Assert.Null(InfrastructureMonitor.Rates(before, after with { Interfaces = new() { ["local"] = (1, 90) } }));
    }
}
