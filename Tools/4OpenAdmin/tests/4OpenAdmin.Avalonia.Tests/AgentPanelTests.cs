using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Headless.XUnit;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    private sealed class NodeSession : ManagementSession, IAgentDiagnostics
    {
        public bool SupportsAgentDiagnostics { get; set; } = true;
        public AgentDiagnosticsPage Data { get; set; }
        public TaskCompletionSource<AgentDiagnosticsPage>? Slow;
        public int Loads, Requests;
        public Guid? Submitted;
        public Guid? LookedUp;

        public NodeSession()
        {
            Permissions = ["services.read", "agents.read", "agents.probe"];
            var frame = GlobalFrame();
            var agent = new AgentObservation(1281, Guid.NewGuid(), "P01", AgentLink.Live, AgentProcess.Running, frame.ServerNow);
            var patch = frame.Services[1281] with { ControlMode = "MonitorOnly", AgentObserved = true,
                Binding = ServiceBinding.Observer(agent.NodeId), HostLabel = agent.NodeName };
            Frame = frame with { Services = frame.Services.SetItem(1281, patch), Agent = agent };
            Generation = frame.Generation;
            AgentProbeItem Row(int minutes, string state, string? observed = null) =>
                new(Guid.NewGuid(), Guid.NewGuid(), state, observed, frame.ServerNow.AddMinutes(-minutes).AddSeconds(30),
                    frame.ServerNow.AddMinutes(-minutes));
            Data = new(agent, "0.5.0", AgentJournalStatus.Readable, 5, false, [
                Row(1, "Observed", "Running"), Row(6, "Unavailable"), Row(10, "Unknown"),
                Row(28, "Observed", "Stopped"), Row(40, "Expired"), Row(54, "Observed", "Running")], null);
        }

        public Task<AgentDiagnosticsPage> GetAgentDiagnosticsAsync(AgentDiagnosticsQuery query, CancellationToken token)
        {
            Loads++;
            LookedUp = query.OperationId;
            return Slow?.Task ?? Task.FromResult(Data with { Match = Data.History.FirstOrDefault(x => x.OperationId == query.OperationId) });
        }

        public Task<AgentProbeItem> RequestAgentProbeAsync(AgentProbeRequest request, CancellationToken token)
        {
            Requests++;
            Submitted = request.OperationId;
            Assert.Equal(Data.Node.NodeId, request.NodeId);
            Assert.Equal(Data.BindingRevision, request.BindingRevision);
            var probe = new AgentProbeItem(request.OperationId, Guid.NewGuid(), "Queued", null, Frame!.ServerNow.AddSeconds(30), null);
            Data = Data with { Pending = true, History = [probe, .. Data.History] };
            return LoseReply ? Task.FromException<AgentProbeItem>(new IOException()) : Task.FromResult(probe);
        }
    }

    [AvaloniaTheory]
    [InlineData(860, 650)]
    [InlineData(1380, 850)]
    public async Task InstanceServicesStaySeparateFromLiveReports(int width, int height)
    {
        var session = new NodeSession();
        var world = Guid.NewGuid();
        var node = session.Data.Node with { NodeName = "Praha-01" };
        session.Data = session.Data with
        {
            Version = "0.5.1", Node = node,
            Instance = new(node.NodeId, "lab", node.NodeName, 1, [
                new(Guid.NewGuid(), InstanceServiceKind.Login, 0, 1, "Přihlášení", null, false),
                new(Guid.NewGuid(), InstanceServiceKind.Patch, 0, 1, "Aktualizace", null, true),
                new(Guid.NewGuid(), InstanceServiceKind.TLog, 0, 1, "Herní záznamy", null, false),
                new(world, InstanceServiceKind.World, 1, 1, "World 1", null, false),
                new(Guid.NewGuid(), InstanceServiceKind.Map, 1, 1, "Mapa 1", world, false),
                new(Guid.NewGuid(), InstanceServiceKind.Map, 1, 2, "Mapa 2", world, false)])
        };
        var vm = new Workspace { EnvironmentName = "Praha-01 · 4Open Lab" };
        await vm.Attach(session);
        var window = new ModuleTestWindow(vm) { Width = width, Height = height };
        window.Show();
        try
        {
            vm.OpenAgentsCommand.Execute(null);
            var panel = vm.Agents;
            Assert.True(panel.ShowingInventory);
            Assert.Equal(6, panel.Inventory.Length);
            Assert.Equal(5, panel.Inventory.Count(row => row.Monitoring == "Pouze registrace"));
            Assert.Contains("World 1", panel.Inventory.Last().Scope);
            Assert.Equal("Běží", panel.Inventory[1].Monitoring);
            Render(window, $"instance-services-{width}");
            var inventory = session.Data.Instance!;
            var live = inventory.Services.Select((s, i) =>
            {
                var report = node with
                {
                    RegisteredId = s.Id, ServiceId = (uint)(s.Group << 16 | (byte)s.Kind << 8 | s.ServerId),
                    Process = i switch { 2 => AgentProcess.Unknown, 5 => AgentProcess.Stopped, _ => AgentProcess.Running }
                };
                return s with { MonitoringSupported = true, Measurement = new(report,
                    i switch { 0 => ControlChannelState.Disconnected, 2 => ControlChannelState.NotConfigured,
                        _ => ControlChannelState.Current },
                    i switch { 4 => MapLinkState.Registered, 5 => MapLinkState.Missing, _ => MapLinkState.Unknown },
                    i == 4 ? 42u : null) };
            }).ToArray();
            session.Data = session.Data with { Version = "0.5.2", Instance = inventory with { Services = live } };
            await panel.RefreshCommand.ExecuteAsync(null);
            Assert.Equal("Běží", panel.Inventory[0].Monitoring);
            Assert.Equal("Odpojeno", panel.Inventory[0].Channel);
            Assert.Equal("Bez měření", panel.Inventory[2].Monitoring);
            Assert.Contains("42", panel.Inventory[4].Registration);
            Assert.True(panel.Inventory[5].Missing);
            Assert.Equal("Zastaven", panel.Inventory[5].Monitoring);
            Render(window, $"instance-monitor-{width}");
            panel.ToggleInventoryCommand.Execute(null);
            Assert.False(panel.ShowingInventory);
            await panel.RefreshCommand.ExecuteAsync(null);
            Assert.False(panel.ShowingInventory);
            Render(window, $"instance-history-{width}");
            panel.ToggleInventoryCommand.Execute(null);
            await panel.ProbeCommand.ExecuteAsync(null);
            Assert.False(panel.ShowingInventory);
            Assert.True(panel.Rows[0].Pending);
            session.Data = session.Data with { Instance = null };
            await panel.RefreshCommand.ExecuteAsync(null);
            Assert.Empty(panel.Inventory);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(860, 650)]
    [InlineData(1380, 850)]
    public async Task NodeOverviewSeparatesHistoryFromCurrentHealth(int width, int height)
    {
        var session = new NodeSession();
        var vm = new Workspace { EnvironmentName = "4Open Lab" };
        await vm.Attach(session);
        Assert.True(vm.Agents.Supported);
        Assert.Equal(0, session.Loads);
        var window = new ModuleTestWindow(vm) { Width = width, Height = height };
        window.Show();
        vm.Services.Selected = vm.Services.Rows.Single(r => r.Id == 1281);
        vm.OpenAgentsCommand.Execute(null);
        Assert.Equal(6, vm.Page);
        var panel = vm.Agents;
        Assert.Equal("P01", panel.Name);
        Assert.Equal("Čitelný", panel.Journal);
        Assert.True(panel.CanProbe);
        Assert.Equal(6, panel.Rows.Length);
        window.UpdateLayout();
        var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.Name == "ProbePatch");
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
        Render(window, $"nodes-{width}");
        await panel.ProbeCommand.ExecuteAsync(null);
        Assert.Equal(1, session.Requests);
        Assert.False(panel.CanProbe);
        Assert.True(panel.Rows[0].Pending);
        Render(window, $"nodes-pending-{width}");
        var result = session.Data.History[0] with { Status = "Observed", Observation = "Stopped", FinishedUtc = session.Frame!.ServerNow };
        session.Data = session.Data with { Pending = false, History = [result, .. session.Data.History.Skip(1)] };
        await panel.RefreshCommand.ExecuteAsync(null);
        Assert.True(panel.CanProbe);
        Assert.Equal("Byl zastaven", panel.Rows[0].Result);
        Assert.Equal("Běží", panel.Process);
        await panel.ToggleSearchCommand.ExecuteAsync(null);
        panel.Lookup = panel.Rows[1].Operation;
        await panel.SearchCommand.ExecuteAsync(null);
        Assert.Equal(panel.Lookup, Assert.Single(panel.Rows).Operation);
        Render(window, $"nodes-search-{width}");
        await panel.ToggleSearchCommand.ExecuteAsync(null);
        session.Data = session.Data with { Journal = AgentJournalStatus.Changed };
        await panel.RefreshCommand.ExecuteAsync(null);
        Assert.False(panel.CanProbe);
        Assert.Contains("Deník se změnil", panel.Hint);
        await panel.ProbeCommand.ExecuteAsync(null);
        Assert.Equal(1, session.Requests);
        Render(window, $"nodes-journal-{width}");
        session.Data = session.Data with { Journal = AgentJournalStatus.Unverified,
            Node = session.Data.Node with { Link = AgentLink.Offline, Process = AgentProcess.Unknown } };
        await panel.RefreshCommand.ExecuteAsync(null);
        Assert.False(panel.Connected);
        Assert.False(panel.CanProbe);
        Render(window, $"nodes-offline-{width}");
        window.Close();
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task NodeLostResponseIsLookedUpByOriginalIdAfterReconnect()
    {
        var session = new NodeSession { LoseReply = true };
        var vm = new Workspace();
        await vm.Attach(session);
        vm.Page = 6;
        await vm.Agents.ProbeCommand.ExecuteAsync(null);
        Assert.Contains("nebude opakovat", vm.Agents.Message);
        session.Online = false;
        await vm.Tick();
        Assert.Empty(vm.Agents.Rows);
        Assert.False(vm.Agents.CanProbe);
        session.Online = true;
        session.Frame = session.Frame! with { Generation = ++session.Generation };
        await vm.Tick();
        Assert.NotNull(session.Submitted);
        Assert.Equal(session.Submitted, session.LookedUp);
        Assert.True(vm.Agents.Rows[0].Pending);
        Assert.False(vm.Agents.CanProbe);
        Assert.Equal(1, session.Requests);
        await vm.Close();
        Assert.Empty(vm.Agents.Rows);
    }

    [AvaloniaFact]
    public async Task NodeUnconfirmedRequestRetainsIdWithoutBlockingFutureChecks()
    {
        var session = new NodeSession { LoseReply = true };
        var vm = new Workspace();
        await vm.Attach(session);
        vm.Page = 6;
        var panel = vm.Agents;
        var before = session.Data;
        await panel.ProbeCommand.ExecuteAsync(null);
        session.Data = before;
        await panel.ToggleSearchCommand.ExecuteAsync(null);
        Assert.False(panel.Searching);
        for (var i = 0; i < 3; i++)
        {
            Assert.False(panel.CanProbe);
            await panel.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(session.Submitted, session.LookedUp);
        }
        Assert.True(panel.CanProbe);
        Assert.True(panel.Searching);
        Assert.Equal(session.Submitted.ToString(), panel.Lookup);
        Assert.Empty(panel.Rows);
        Assert.Contains("nepotvrdil", panel.Message);
        await panel.ToggleSearchCommand.ExecuteAsync(null);
        Assert.Equal(before.History.Length, panel.Rows.Length);
        Assert.Equal(1, session.Requests);
        await vm.Close();
    }

    [AvaloniaTheory]
    [InlineData(AgentJournalStatus.Unavailable, false)]
    [InlineData(AgentJournalStatus.Disabled, false)]
    [InlineData(AgentJournalStatus.Unverified, false)]
    [InlineData(AgentJournalStatus.Advertised, true)]
    public async Task NodeJournalStateControlsProbeAvailability(AgentJournalStatus status, bool allowed)
    {
        var session = new NodeSession();
        session.Data = session.Data with { Journal = status };
        var vm = new Workspace();
        await vm.Attach(session);
        vm.Page = 6;
        Assert.Equal(allowed, vm.Agents.CanProbe);
        Assert.NotEqual("Čitelný", vm.Agents.Journal);
        await vm.Agents.ProbeCommand.ExecuteAsync(null);
        Assert.Equal(allowed ? 1 : 0, session.Requests);
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task NodeReadOnlyAndOlderHostCannotSubmitAndStaleResultsAreIgnored()
    {
        var session = new NodeSession { Permissions = ["services.read", "agents.read"] };
        var vm = new Workspace();
        await vm.Attach(session);
        vm.Page = 6;
        Assert.True(vm.Agents.Supported);
        Assert.False(vm.Agents.CanRequest);
        await vm.Agents.ProbeCommand.ExecuteAsync(null);
        Assert.Equal(0, session.Requests);
        session.Slow = new();
        var old = vm.Agents.RefreshCommand.ExecuteAsync(null);
        session.SupportsAgentDiagnostics = false;
        await vm.Tick();
        session.Slow.SetResult(session.Data);
        await old;
        Assert.Equal(0, vm.Page);
        Assert.Empty(vm.Agents.Rows);
        Assert.False(vm.Agents.Supported);
        await vm.Close();
    }
}
