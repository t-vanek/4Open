using System.Collections.Immutable;
using Avalonia.Headless.XUnit;
using FourOpen.Admin.Client;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [AvaloniaTheory]
    [InlineData(860,650)]
    [InlineData(1260,800)]
    public async Task PlayerCountsCompareFreshMainCharactersWithinOneWorld(int width, int height)
    {
        var frame = DiagnosticFrame();
        MonitoringFrame At(int seconds, uint world = 0)
        {
            var now = frame.ServerNow.AddSeconds(seconds);
            return frame with { ServerNow = now, CapturedAt = now,
                Samples = frame.Samples.ToImmutableDictionary(k => k.Key, k => k.Value with
                {
                    Users = k.Key == 101 ? world : k.Key == 103 ? 1u : 0u,
                    ActiveUsers = 12, ReceivedAt = now
                }) };
        }
        var session = new ManagementSession { Frame = At(0) };
        var vm = new Workspace { EnvironmentName = "4Open Test" };
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = width, Height = height };
        window.Show();
        var row = vm.Services.Rows.Single(s => s.Id == 101);
        Assert.Null(row.Issue);
        async Task Read(MonitoringFrame f) { session.Frame = f; await vm.Tick(); }
        await Read(At(2));
        Assert.Null(row.Issue);
        await Read(At(4));
        Assert.Contains("World hlásí 0, mapy celkem 1", row.Issue!.Next);
        Render(window, $"player-counts-{width}");
        Assert.Equal("Porovnat počty", vm.Services.PriorityAction);
        vm.Services.OpenPriorityCommand.Execute(null);
        Assert.True(vm.Services.PolicyTab);
        Assert.Contains("Map 01", row.PlayerComparison);
        Render(window, $"player-comparison-{width}");
        var mismatch = Assert.Single(vm.Notifications.Items, x => x.Problem?.Code == ServiceIssueCode.PlayerMismatch);
        await Read(At(5,1));
        Assert.True(vm.Notifications.Items.Single(x => x.Id == mismatch.Id).Resolved);
        Assert.Empty(row.PlayerComparison);
        Assert.Null(row.Issue);
        await Read(At(6));
        await Read(Disconnect(At(10),103));
        Assert.Null(row.Issue);
        await Read(At(11));
        await Read(At(15) with { Samples = At(7).Samples });
        Assert.Null(row.Issue);
        await Read(At(16));
        Assert.Null(row.Issue);
        await vm.Close();
        window.Close();
    }
}
