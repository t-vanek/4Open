using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

// One per authenticated workspace. Tracking can only read, never re-submit a command.
internal sealed class OperationTracker(ServiceJournal journal, IServiceManagement api,
    Action<ServiceActionReport, MonitoringFrame> display, Action<Guid> unverified, Action<Guid> invalidPlan) : IDisposable
{
    private sealed class Watch
    {
        public int Failures;
        public DateTimeOffset Next;
        public ServiceActionReport? Observe;
    }

    private readonly Dictionary<Guid, Watch> _watch = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<Guid> _unverified = [];
    private bool _reading;

    internal Guid[] Restore()
    {
        var ids = journal.Read();
        foreach (var id in ids) Track(id);
        return ids;
    }

    internal void Register(Guid id)
    {
        journal.Add(id);
        Track(id);
    }

    internal void Track(Guid id) => _watch.TryAdd(id, new());
    internal void Observe(ServiceActionReport report) => _watch[report.Result.OperationId] = new() { Observe = report };

    internal void Finish(Guid id)
    {
        if (_watch.Remove(id) || _unverified.Remove(id)) journal.Remove(id);
    }

    internal async Task Poll(IDesktopAdminSession session, MonitoringFrame frame)
    {
        if (_reading || frame.Source == MonitoringSource.Offline) return;
        _reading = true;
        var token = _stop.Token;
        bool Current() => !token.IsCancellationRequested && session.Generation == frame.Generation &&
            !session.Completion.IsCompleted && session.ReadMonitoring().Source != MonitoringSource.Offline;
        try
        {
            foreach (var (id, watch) in _watch.ToArray())
            {
                if (!Current()) break;
                if (_watch.GetValueOrDefault(id) != watch) continue;
                if (watch.Observe is { } report) { display(report, frame); continue; }
                if (frame.ServerNow < watch.Next) continue;
                ServiceActionReport details;
                try { details = await api.GetServiceActionReportAsync(id, token); }
                catch (ControlException ex) when (ex.Code == "InvalidPlan")
                {
                    if (!Current() || _watch.GetValueOrDefault(id) != watch) return;
                    invalidPlan(id);
                    continue;
                }
                catch (Exception)
                {
                    if (!Current() || _watch.GetValueOrDefault(id) != watch) return;
                    watch.Next = frame.ServerNow.AddSeconds(1 << watch.Failures);
                    if (++watch.Failures < 5) continue;
                    _unverified.Add(id);
                    unverified(id);
                    _watch.Remove(id); // Leave the journal entry for the next sign-in.
                    continue;
                }
                if (!Current() || _watch.GetValueOrDefault(id) != watch) return;
                watch.Failures = 0;
                watch.Next = frame.ServerNow.AddSeconds(2);
                display(details, session.ReadMonitoring());
            }
        }
        finally { _reading = false; }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
        _watch.Clear();
        _unverified.Clear();
    }
}
