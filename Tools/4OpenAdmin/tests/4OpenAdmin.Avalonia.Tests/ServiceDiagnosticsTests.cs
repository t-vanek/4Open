using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using System.Collections.Immutable;
using Xunit;
using Machine = FourOpen.Orchestrator.Contracts.V2.MachineSample;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    private static MonitoringFrame DiagnosticFrame()
    {
        var f = HealthyFrame(14);
        var services = f.Services.Values.ToImmutableDictionary(s => s.Id, s => s with
        {
            TypeId = s.TypeId switch { 1 => 3, 2 => 8, _ => 4 },
            HostLabel = s.GroupId == 1 ? "SRV-01" : "SRV-02", LocalMetrics = s.GroupId == 1
        });
        var advice = services.Values.ToImmutableDictionary(s => s.Id, s => new ServiceAdvice(s.Id,
            s.Id == 103 ? Recommendation.Unknown : Recommendation.Observe,
            s.Id == 103 ? PolicyReason.DependencyUnknown : PolicyReason.None,
            s.TypeId == 3 ? [] : s.Id == 103 ?
                [new(101, DependencyKind.RequiresHealthy, CheckState.Satisfied),
                 new(101, DependencyKind.RequiresRegistration, CheckState.Unknown),
                 new(101, DependencyKind.WorldRestart, CheckState.Satisfied)] :
                [new(s.GroupId == 1 ? 101u : 201u, DependencyKind.WorldRestart, CheckState.Satisfied)]));
        return f with
        {
            Services = services, Advice = advice, HasObservation = true,
            MachineSamples = ImmutableDictionary<byte, Machine>.Empty.Add(1, new(1, f.ServerNow, 36, 61, 8.3f)),
            Types = ImmutableDictionary<byte, string>.Empty.Add(3, "World").Add(4, "Map").Add(8, "Relay")
        };
    }

    [AvaloniaFact]
    public async Task TopologyShowsUnknownRegistrationAndNeverSendsAnyCommand()
    {
        var f = DiagnosticFrame();
        var session = new ManagementSession { Frame = f };
        var vm = new Workspace { EnvironmentName = "4Open • Test" };
        await vm.Attach(session);
        var view = vm.Services;
        var window = new ModuleTestWindow(vm) { Width = 1380, Height = 850 };
        window.Show();
        void PressButton(string name)
        {
            window.UpdateLayout();
            var b = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == name);
            Assert.True(b.IsEffectivelyVisible && b.Focus());
            Press(window, PhysicalKey.Enter);
        }
        PressButton("TopologyMode");
        Assert.True(view.Topology);
        view.Selected = view.Rows.Single(x => x.Id == 103);
        Assert.True(view.PolicyTab);
        var related = Assert.Single(view.Conditions);
        Assert.Equal(101u, related.Id);
        Assert.True(related.Warning);
        Assert.Contains("Registraci Mapy nelze ověřit", related.Explanation);
        Assert.Contains("Registrovaná spojení: 0", view.WorldConnections);
        Assert.DoesNotContain("World 02", view.WorldConnections);
        Assert.Contains("Služba odpovídá", related.Explanation);
        Assert.Null(view.PriorityService);
        Assert.Contains("World 01", view.Selected.Dependencies);
        Render(window, "topology");
        view.JumpCommand.Execute(101u);
        Assert.Equal(101u, view.Selected!.Id);
        Assert.Contains("Worldu", view.Impact);
        Press(window, PhysicalKey.Escape);
        Assert.Equal(103u, view.Selected!.Id);
        view.Grouping = "Podle hostitele";
        Assert.Contains("SRV-01", view.Rows[0].Section);
        window.Width = 860;
        window.Height = 650;
        Dispatcher.UIThread.RunJobs();
        Render(window, "conditions-small");
        Assert.Equal(0, session.Submissions);
        Assert.Equal(0, session.Reads);
        session.Online = false;
        await vm.Tick();
        Assert.Empty(view.Conditions);
        Assert.Empty(view.WorldConnections);
        Assert.Equal("Neověřeno", view.Selected.Suggestion);
        session.Online = true;
        session.Frame = f with { HasObservation = false, Advice = ImmutableDictionary<uint, ServiceAdvice>.Empty };
        await vm.Tick();
        Assert.Contains("Ověřte verzi Orchestratoru", view.PolicySummary);
        Assert.Empty(view.Conditions);
        Assert.Equal(0, session.Submissions);
        window.Close();
    }

    [Fact]
    public void WorldCountCannotProveMapRegistrationOrSurviveAReplacedLink()
    {
        var f = DiagnosticFrame();
        var view = new ServicesViewModel();
        var sample = f.Samples[101] with { Sessions = 7 };
        f = f with { Samples = f.Samples.SetItem(101, sample) };
        view.Update(f);
        view.Selected = view.Rows.Single(x => x.Id == 103);
        view.DetailTab = "policy";
        Assert.Contains("Registrovaná spojení: 7", view.WorldConnections);
        Assert.Contains("nelze ověřit", Assert.Single(view.Conditions).Explanation);

        var next = f.ServerNow.AddSeconds(1);
        var world = f.Services[101] with { LinkGeneration = 4, ConnectedAtUtc = next };
        var restarted = f with { Services = f.Services.SetItem(101, world), ServerNow = next, CapturedAt = next };
        view.Update(restarted);
        Assert.DoesNotContain("spojení: 7", view.WorldConnections);
        var current = restarted with
        {
            Samples = f.Samples.SetItem(101, sample with { LinkGeneration = 4, ReceivedAt = next, Sessions = 1 })
        };
        view.Update(current);
        Assert.Contains("Registrovaná spojení: 1", view.WorldConnections);
        view.Update(current with { Services = current.Services.SetItem(103,
            f.Services[103] with { LinkGeneration = 5, ConnectedAtUtc = next.AddMilliseconds(10) }) });
        Assert.Contains("Čekáme", view.WorldConnections);
        view.Update(current with { ServerNow = next.AddSeconds(61) });
        Assert.Contains("Čekáme", view.WorldConnections);
        view.Update(current with { HasObservation = false, Advice = ImmutableDictionary<uint, ServiceAdvice>.Empty });
        Assert.Empty(view.Conditions);
        Assert.Contains("nepotvrzuje", view.WorldConnections);
        view.Update(current with { Services = current.Services.Remove(101) });
        Assert.Contains("chybí World", view.WorldConnections);
        Assert.DoesNotContain("World 02", view.WorldConnections);
    }

    [AvaloniaFact]
    public async Task ChartsPreserveGapsLimitHistoryAndNeverAttributeLocalMetricsToRemoteMaps()
    {
        var f = DiagnosticFrame();
        var session = new ManagementSession { Frame = f };
        var vm = new Workspace { EnvironmentName = "4Open • Test" };
        await vm.Attach(session);
        var view = vm.Services;
        var row = view.Rows.First(x => x.Id == 103);
        for (int i = 1; i <= 65; i++)
        {
            var now = f.ServerNow.AddSeconds(i * 5);
            var samples = f.Samples.ToImmutableDictionary(x => x.Key, x => x.Value with
            {
                ReceivedAt = now, Users = (uint)(92 + 13 * Math.Sin(i / 5d) + i % 4),
                Sessions = (uint)(120 + 20 * Math.Cos(i / 7d)), PingMs = (uint)(9 + i % 5 + (i % 31 == 0 ? 14 : 0))
            });
            session.Frame = f with { ServerNow = now, CapturedAt = now, Samples = samples, SampleSequence = i + 1,
                MachineSamples = f.MachineSamples.SetItem(1, f.MachineSamples[1] with { ReceivedAt = now }) };
            session.Online = i is < 40 or > 42;
            await vm.Tick();
        }
        view.Selected = row;
        view.DetailTab = "performance";
        Assert.Contains(view.UsersSeries!.Points, p => p.Gap);
        Assert.Contains("36 %", view.HostMetrics);
        var window = new ModuleTestWindow(vm) { Width = 1380, Height = 900 };
        window.Show();
        Render(window, "performance");
        view.PeriodIndex = 2;
        Assert.True(view.UsersSeries.Points.Length > 60);
        view.Selected = view.Rows.Single(x => x.Id == 201);
        Assert.DoesNotContain("36 %", view.HostMetrics);
        await vm.LogoutCommand.ExecuteAsync(null);
        Assert.Null(view.UsersSeries);
        Assert.Empty(view.Rows);
        window.Close();
    }

    [Fact]
    public void TwoHundredServiceHistoriesStayBoundedOverASimulatedDay()
    {
        var f = HealthyFrame(200);
        var health = new ServiceHealth(ServiceStatus.Running, ServiceResponse.Healthy, false);
        var histories = f.Services.Values.Select(s => (Service: s, History: new ServiceMetricsHistory())).ToArray();
        // One observation per simulated minute across all services, with duplicate UI reads.
        for (var i = 1; i <= 1440; ++i)
        {
            var now = f.ServerNow.AddMinutes(i);
            var frame = f with { ServerNow = now, Samples = f.Samples.ToImmutableDictionary(x => x.Key,
                x => x.Value with { ReceivedAt = now }) };
            foreach (var (service, history) in histories)
            {
                history.Observe(frame, service, health);
                history.Observe(frame, service, health);
            }
        }
        Assert.All(histories, pair => Assert.Equal(720, pair.History.Count));
    }
}
