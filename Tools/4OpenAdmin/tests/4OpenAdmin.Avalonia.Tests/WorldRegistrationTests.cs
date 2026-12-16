using Avalonia.Headless.XUnit;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    private static MonitoringFrame RegistrationsFrame(params WorldMapRegistration[] maps)
    {
        var f = DiagnosticFrame();
        var sample = f.Samples[101] with { Sessions = (uint)maps.Length, RegisteredMaps = maps };
        var registered = maps.Any(m => m.InstanceId == 1);
        return f with
        {
            Samples = f.Samples.SetItem(101, sample),
            Advice = f.Advice.SetItem(103, new(103,
                registered ? Recommendation.Observe : Recommendation.Degraded,
                registered ? PolicyReason.None : PolicyReason.Dependency,
                [new(101, DependencyKind.RequiresRegistration, registered ? CheckState.Satisfied : CheckState.Unmet)]))
        };
    }

    [Fact]
    public void RegistrationIsBoundToCurrentWorldAndMapLinks()
    {
        var f = RegistrationsFrame(new WorldMapRegistration(1, 0, 17));
        var view = new ServicesViewModel();
        view.Update(f);
        view.Selected = view.Rows.Single(x => x.Id == 103);
        view.DetailTab = "policy";
        Assert.Empty(view.WorldConnections);
        Assert.Equal("0", Assert.Single(view.Registrations).Count);
        Assert.Equal(17L, view.Registrations[0].Registration.Generation);
        Assert.False(Assert.Single(view.Conditions).Warning);
        Assert.Equal(CheckState.Unknown, MapRegistration.Read(f, f.Services[202], f.Services[101]).State);
        var map = f.Services[103] with { LinkGeneration = 4, ConnectedAtUtc = f.ServerNow.AddMilliseconds(-2) };
        var world = f.Services[101] with { LinkGeneration = 4 };
        foreach (var stale in new[] {
            f with { ServerNow = f.ServerNow.AddSeconds(5) },
            f with { Services = f.Services.SetItem(103, map) },
            f with { Services = f.Services.SetItem(101, world) },
            Disconnect(f, 101) })
        {
            view.Update(stale);
            var row = Assert.Single(view.Registrations);
            Assert.Equal(CheckState.Unknown, row.Registration.State);
            Assert.Equal("—", row.Count);
            Assert.Contains("nelze ověřit", Assert.Single(view.Conditions).Explanation);
        }
        view.Update(f with { Source = MonitoringSource.Offline });
        Assert.Empty(view.Registrations);
    }

    [Fact]
    public void MissingMapRaisesOneIncidentAndOnlyFreshEvidenceResolvesIt()
    {
        var f = RegistrationsFrame(new WorldMapRegistration(2, 101, 17));
        var view = new ServicesViewModel();
        var bell = new NotificationCenter();
        void Send(MonitoringFrame frame)
        {
            view.Update(frame);
            bell.Update(frame, true, true, true, view.Rows);
        }
        NotificationEntry Incident() => Assert.Single(bell.Entries, e =>
            e.Problem?.Code == ServiceIssueCode.RegistrationMissing);
        Send(f);
        var first = Incident();
        Assert.True(first.Active);
        Assert.Equal(103u, first.ServiceId);
        Assert.Equal(103u, view.PriorityService!.Id);
        var report = f.Samples[101];
        Send(f with { Samples = f.Samples.SetItem(101, report with { RegisteredMaps = null }) });
        Assert.Equal("Stav neověřen", Incident().Status);
        Send(f with { ServerNow = f.ServerNow.AddSeconds(6) });
        Assert.True(Incident().Active);
        Send(f with { Samples = f.Samples.SetItem(101, report with { RegisteredMaps = [new(1, 101, 18)] }),
            Advice = f.Advice.Remove(103) });
        Assert.Equal(first.Id, Incident().Id);
        Assert.False(Incident().Active);
        Assert.Equal("Vyřešeno", Incident().Status);
    }

    [Fact]
    public void EmptyRegistrationReportNeedsAnUnambiguousWorldForAutomaticWarning()
    {
        var f = RegistrationsFrame();
        f = f with { Advice = f.Advice.Remove(103) };
        var map = f.Services[103];
        bool Missing(MonitoringFrame frame) => ServiceIssueEvaluator.Evaluate(frame, map,
            ServiceHealthEvaluator.Evaluate(frame, map)).Any(p => p.Code == ServiceIssueCode.RegistrationMissing);
        Assert.True(Missing(f));
        Assert.False(Missing(f with { Services = f.Services.SetItem(201, f.Services[201] with { GroupId = 1 }) }));
        Assert.False(Missing(f with { Source = MonitoringSource.Synchronizing }));
    }

    [AvaloniaTheory]
    [InlineData(860, 650)]
    [InlineData(1380, 850)]
    public async Task WorldListsRegisteredPlayersAndUnconfiguredMapsWithoutCommands(int width, int height)
    {
        var f = RegistrationsFrame(new(2, 94, 17), new(3, 7, 18));
        var map = f.Services[103] with { Id = 104, InstanceId = 2, Name = "Map 02" };
        f = f with { Services = f.Services.Add(104, map),
            Samples = f.Samples.Add(104, f.Samples[103] with { ServiceId = 104, Users = 94 }) };
        var session = new ManagementSession { Frame = f };
        var vm = new Workspace { EnvironmentName = "4Open • Test" };
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = width, Height = height };
        window.Show();
        var view = vm.Services;
        view.Selected = view.Rows.Single(x => x.Id == 101);
        view.DetailTab = "policy";
        Assert.Collection(view.Registrations,
            row => Assert.True(row.Missing),
            row => Assert.Equal("94", row.Count),
            row => Assert.Contains("mimo přehled", row.Name));
        Assert.Contains("neeviduje", view.PolicyExplanation);
        Render(window, $"registrations-{width}");
        view.Selected = view.Rows.Single(x => x.Id == 103);
        view.DetailTab = "policy";
        Assert.True(Assert.Single(view.Registrations).Missing);
        Render(window, $"map-registration-{width}");
        Assert.Equal(0, session.Submissions);
        Assert.Equal(0, session.Reads);
        window.Close();
        await vm.Close();
    }
}
