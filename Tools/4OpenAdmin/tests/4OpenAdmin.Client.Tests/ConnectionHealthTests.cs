namespace FourOpen.Admin.Client.Tests;

public sealed class ConnectionHealthTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(0, 0, 500)]
    [InlineData(1, 1, 1000)]
    [InlineData(2, 2, 2000)]
    [InlineData(8, 9, 4000)]
    [InlineData(9, 10, 5000)]
    [InlineData(25, 60, 15000)]
    [InlineData(90, 300, 30000)]
    public void AdaptiveRetryHasBoundedJitter(int attempt, int elapsed, int expected)
    {
        var delay = ConnectionHealth.Delay(attempt, TimeSpan.FromSeconds(elapsed));
        Assert.InRange(delay.TotalMilliseconds, expected, expected + 249);
    }

    [Fact]
    public void ResponsiveControlDoesNotResetTheSocketEvenWhenMonitoringStalls()
    {
        var clock = new Clock();
        var health = new ConnectionHealth(clock);
        health.Opened();
        for (int i = 0; i < 10; i++)
        {
            Assert.False(health.Missed());
            clock.Now = clock.Now.AddSeconds(12);
            health.Responded(TimeSpan.FromMilliseconds(20));
        }
        Assert.False(health.Missed());
        clock.Now = clock.Now.AddSeconds(24);
        Assert.False(health.Missed());
        clock.Now = clock.Now.AddSeconds(1);
        Assert.True(health.Missed());
        health.Interrupted(LinkEvent.NoResponse);
        health.Interrupted(LinkEvent.Interrupted);
        clock.Now = clock.Now.AddSeconds(14);
        health.Opened();
        Assert.False(health.Missed());
        var report = health.Report();
        Assert.Equal(1, report.Interruptions);
        Assert.Equal(TimeSpan.FromSeconds(14), report.TotalOutage);
        Assert.Equal(LinkEvent.NoResponse, report.LastFailure);
    }

    [Fact]
    public void DayOfHeartbeatSamplesAndFrequentOutagesKeepBoundedHistory()
    {
        var clock = new Clock();
        var health = new ConnectionHealth(clock);
        health.Opened();
        var start = clock.Now;
        for (int i = 1; i <= 8640; i++)
        {
            clock.Now = start.AddSeconds(i * 10);
            if (i % 80 == 0)
            {
                health.Interrupted(LinkEvent.Interrupted);
                health.Trying();
                health.Opened();
            }
            health.Responded(TimeSpan.FromMilliseconds(20));
        }
        var report = health.Report();
        Assert.Equal(108, report.Interruptions);
        Assert.Equal(128, report.Events.Length);
        Assert.Equal(181, report.Latencies.Length);
        Assert.True(report.Latencies[^1].Gap);
        Assert.False(report.Latencies[^2].Gap);
        Assert.True(ConnectionHealth.Woke(start, clock.Now));
        Assert.False(ConnectionHealth.Woke(start, start.AddSeconds(1)));
    }
}
