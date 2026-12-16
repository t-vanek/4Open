using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Headless.XUnit;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    private sealed class HistorySession : ManagementSession, IServiceHistory, IAuditReader
    {
        public bool SupportsServiceHistory { get; set; } = true;
        public bool SupportsAuditSearch { get; set; } = true;
        public List<ServiceHistoryQuery> Queries { get; } = [];
        public int Searches;
        public int LegacyAudits;
        public TaskCompletionSource<ServiceHistoryPage>? Delayed;
        public CancellationToken LastToken;
        public Task<ServiceHistoryPage> ListMyServiceActionsAsync(ServiceHistoryQuery query, CancellationToken token)
        {
            Queries.Add(query);
            LastToken = token;
            if (Delayed != null) return Delayed.Task;
            if (Saved == null || query.Continuation != null) return Task.FromResult(new ServiceHistoryPage([], null));
            return Task.FromResult(new ServiceHistoryPage([
                new(Saved.Result.OperationId, Saved.AcceptedUtc, "Stop", 101, "World 01", 103,
                    "Map 01", "Partial", "RestartNotPersisted"),
                new(Guid.NewGuid(), Saved.AcceptedUtc.AddMinutes(-11), "Start", 103, "Map 01", 103, "Map 01", "Applied", null)
            ], "second"));
        }
        public Task<AuditSearchPage> SearchAuditAsync(AuditSearchQuery query, CancellationToken token)
        {
            Searches++;
            return Task.FromResult(new AuditSearchPage([
                new(Guid.NewGuid(), DateTimeOffset.UtcNow, OperatorId, "Stop/101/", "RestartNotPersisted", null, Saved?.Result.OperationId),
                new(Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(-1), OperatorId, "ExecuteServiceAction", "Handled", Guid.NewGuid(), Saved?.Result.OperationId)
            ], null));
        }
        public Task<AuditPage> GetAuditAsync(int limit, CancellationToken token)
        {
            LegacyAudits++;
            Assert.Equal(100, limit);
            return Task.FromResult(new AuditPage([]));
        }
    }

    [AvaloniaFact]
    public async Task HistoryFromAnotherDeviceNavigatesToMapWithoutReplayingStop()
    {
        var session = new HistorySession
        {
            Permissions = ["services.read", "operations.read.own", "audit.read", "game.operations.read.own"]
        };
        var plan = await session.PreviewServiceActionAsync(new(Guid.NewGuid(), 101, "Stop"), default);
        await session.ExecuteServiceActionAsync(new(Guid.NewGuid(), Guid.NewGuid(), plan.PlanId), default);
        var vm = new Workspace { JournalRoot = Directory.CreateTempSubdirectory().FullName, EnvironmentName = "4Open • Test" };
        await vm.Attach(session);
        Assert.Empty(session.Queries);
        var window = new ModuleTestWindow(vm) { Width = 1260, Height = 820 };
        window.Show();
        vm.Services.Selected = vm.Services.Rows.Single(s => s.Id == 103);
        vm.ServiceHistoryCommand.Execute(null);
        var first = Assert.Single(session.Queries);
        Assert.Equal(103u, first.ServiceId);
        Assert.Equal(TimeSpan.FromDays(1), first.UntilUtc - first.FromUtc);
        Assert.Equal(50, first.Limit);
        var view = vm.Operations;
        Render(window, "history");
        var entry = window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("entry"));
        Assert.Same(view.OpenCommand, entry.Command);
        view.OpenCommand.Execute(entry.CommandParameter);
        Assert.Equal("Partial", view.Detail!.Status);
        Assert.Equal(103u, view.Member!.ServiceId);
        Assert.Contains("zápis selhal", view.Detail.Detail);
        Assert.Equal(2, view.Rows.Length);
        Render(window, "history-detail");
        window.Width = 860;
        window.Height = 650;
        Render(window, "history-compact");
        var link = window.GetVisualDescendants().OfType<Button>().Single(b => b.Command == view.ShowServiceCommand);
        Assert.True(link.IsEffectivelyVisible);
        view.BackCommand.Execute(null);
        Render(window, "history-small");
        await view.OpenCommand.ExecuteAsync(view.Rows[0]);
        view.ShowServiceCommand.Execute(null);
        Assert.Equal(0, vm.Page);
        Assert.Equal(103u, vm.Services.Selected!.Id);
        Assert.Equal(1, session.Submissions);
        vm.Page = 3;
        await view.NextCommand.ExecuteAsync(null);
        Assert.Equal("second", session.Queries[^1].Continuation);
        Assert.Equal(first.UntilUtc, session.Queries[^1].UntilUtc);
        view.StateIndex = 1;
        view.EndDate = "2026-10-12";
        await view.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(new[] { "Partial", "Failed", "Unknown" }, session.Queries[^1].States);
        Assert.True(session.Queries[^1].IncludeReadinessIssues);
        Assert.False(first.IncludeReadinessIssues);
        Assert.Null(session.Queries[^1].Continuation);
        Assert.Equal(13, session.Queries[^1].UntilUtc.Day);
        Assert.Equal(0, session.Searches);
        vm.ShowTabCommand.Execute("audit");
        await vm.Tick();
        Assert.Equal(1, session.Searches);
        Assert.Equal(2, vm.Audit.Rows.Length);
        Render(window, "audit-small");
        window.Width = 1200;
        window.Height = 800;
        Render(window, "audit");
        vm.Audit.Operation = Guid.NewGuid().ToString();
        await vm.Audit.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(1, session.Searches);
        Assert.Empty(vm.Audit.Rows);
        Assert.Contains("operátora", vm.Audit.Notice);
        window.Close();
    }

    [AvaloniaFact]
    public async Task LateHistoryCannotCrossFiltersGenerationOrLogout()
    {
        var session = new HistorySession();
        var vm = new Workspace { JournalRoot = Directory.CreateTempSubdirectory().FullName };
        await vm.Attach(session);
        var view = vm.Operations;
        for (int step = 0; step < 3; step++)
        {
            session.Delayed = new();
            var load = view.RefreshCommand.ExecuteAsync(null);
            var token = session.LastToken;
            Assert.True(view.Loading);
            if (step == 0) view.Service = "103";
            if (step == 1)
            {
                session.Generation++;
                session.Frame = session.Frame! with { Generation = session.Generation };
                await vm.Tick();
            }
            if (step == 2) await vm.LogoutCommand.ExecuteAsync(null);
            Assert.True(token.IsCancellationRequested);
            session.Delayed.SetResult(new([new(Guid.NewGuid(), DateTimeOffset.UtcNow, "Start", 1, "old", 1, "old", "Applied", null)], "stale"));
            await load;
            Assert.Empty(view.Rows);
            Assert.False(view.HasNext);
            Assert.False(view.Loading);
        }
        Assert.Equal("", view.Service);
    }

    [AvaloniaFact]
    public async Task LegacyAuditIsIndependentAndHistoryCanBeReadWithDelayedMonitoring()
    {
        var session = new HistorySession { Permissions = ["services.read", "audit.read"], SupportsAuditSearch = false };
        var vm = new Workspace { JournalRoot = Directory.CreateTempSubdirectory().FullName };
        await vm.Attach(session);
        vm.Page = 3;
        Assert.True(vm.ShowingAudit);
        Assert.False(vm.CanReadServices);
        Assert.Equal(1, session.LegacyAudits);
        Assert.Contains("100", vm.Audit.Notice);
        Assert.Equal(0, session.Searches);
        await vm.LogoutCommand.ExecuteAsync(null);
        var older = new HistorySession { SupportsServiceHistory = false, Missing = true };
        var plan = await older.PreviewServiceActionAsync(new(Guid.NewGuid(), 101, "Start"), default);
        var id = Guid.NewGuid();
        await older.ExecuteServiceActionAsync(new(Guid.NewGuid(), id, plan.PlanId), default);
        older.Frame = older.Frame! with { Source = MonitoringSource.Delayed };
        await vm.Attach(older);
        vm.Page = 3;
        Assert.False(vm.Live);
        Assert.False(vm.CanAudit);
        Assert.False(vm.CanAuto);
        Assert.Empty(older.Queries);
        vm.Operations.Lookup = id.ToString();
        await vm.Operations.FindCommand.ExecuteAsync(null);
        Assert.Equal("Applied", vm.Operations.Detail!.Status);
        Assert.Equal(1, older.LegacyReads);
        await vm.Close();
    }

    [AvaloniaFact]
    public async Task MissingReportRetriesAreBoundedAndDoNotInventServerUnknown()
    {
        var session = new HistorySession { LoseReply = true, Missing = true };
        var vm = new Workspace { JournalRoot = Directory.CreateTempSubdirectory().FullName };
        await vm.Attach(session);
        vm.Services.Selected = vm.Services.Rows.First();
        await vm.PreviewServiceCommand.ExecuteAsync("Stop");
        await vm.ConfirmServiceCommand.ExecuteAsync(null);
        Assert.Empty(session.Queries);
        Assert.Equal(session.Saved!.Result.OperationId.ToString(), vm.Operations.Lookup);
        Assert.True(vm.Operations.Detail!.Pending);
        vm.Page = 0;
        session.Online = false;
        await vm.Tick();
        Assert.Equal(0, session.Reads);
        session.Online = true;
        for (int i = 0; i < 7; i++)
        {
            session.Frame = session.Frame! with { ServerNow = session.Frame.ServerNow.AddSeconds(16) };
            await vm.Tick();
        }
        Assert.Equal("Unverified", Assert.Single(vm.History).Status);
        Assert.Single(new ServiceJournal(vm.JournalRoot, session).Read());
        Assert.Equal(5, session.Reads);
        Assert.Equal(0, session.LegacyReads);
        Assert.Equal(1, session.Submissions);
        session.Missing = false;
        vm.Operations.Lookup = session.Saved!.Result.OperationId.ToString();
        await vm.Operations.FindCommand.ExecuteAsync(null);
        Assert.Equal("Partial", Assert.Single(vm.History).Status);
        Assert.Empty(new ServiceJournal(vm.JournalRoot, session).Read());
        await vm.Close();
    }
}
