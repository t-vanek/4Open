using Avalonia.Headless.XUnit;
using FourOpen.Admin.Client;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    private sealed class LinkSession : FakeSession, IConnectionDiagnostics
    {
        public int Attempts;
        public void RetryNow() => Attempts++;
        public bool Available = true;
        public ConnectionReport ReadConnection()
        {
            var now = DateTimeOffset.UtcNow;
            return new(now, now.AddMinutes(-42), Available, Online ? 0 : 6, Online ? null : now.AddSeconds(8),
                Online ? TimeSpan.Zero : TimeSpan.FromSeconds(73), 2, TimeSpan.FromSeconds(117), LinkEvent.NoResponse,
                Online ? TokenStatus.Valid : TokenStatus.Waiting, now.AddMinutes(11),
                Enumerable.Range(0, 181).Select(i => new LatencyPoint(now.AddSeconds((i - 180) * 10),
                    12 + i % 7 + (i % 29 == 0 ? 14 : 0), i == 82)).ToArray(),
                [new(now.AddMinutes(-12), LinkEvent.Interrupted, 0), new(now.AddMinutes(-11), LinkEvent.Restored, 1),
                 new(now.AddMinutes(-2), LinkEvent.Renewed, 0)]);
        }
    }

    [AvaloniaTheory]
    [InlineData(860, 650)]
    [InlineData(1200, 800)]
    public async Task ConnectionPageOffersSafeExportAndOnlyRetriesTheDesktop(int width, int height)
    {
        var vm = new Workspace { EnvironmentName = "4Open Docker", Endpoint = "sensitive-host" };
        var session = new LinkSession();
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = width, Height = height };
        window.Show();
        vm.Page = 4;
        await vm.Tick();
        Assert.Equal("Připojeno", vm.Connection.Status);
        Assert.False(vm.Connection.CanRetry);
        Assert.Equal(181, vm.Connection.Series.Points.Length);
        var export = vm.Connection.Export();
        Assert.Contains("Renewed", export);
        Assert.DoesNotContain("sensitive-host", export);
        Assert.DoesNotContain("4Open Docker", export);
        Render(window, $"connection-{width}");
        session.Online = false;
        await vm.Tick();
        Assert.True(vm.Connection.CanRetry);
        Assert.Equal("Pokus 7 za 8 s", vm.Connection.Age);
        Assert.Equal("Server nedostupný", vm.Connection.Status);
        Render(window, $"connection-offline-{width}");
        vm.Connection.RetryCommand.Execute(null);
        Assert.Equal(1, session.Attempts);
        Assert.Equal(0, session.Writes);
        session.Available = false;
        await vm.Tick();
        Assert.Equal("Síť nedostupná", vm.Connection.Status);
        await vm.Close();
        Assert.Null(vm.Connection.Export());
        window.Close();
    }
}
