using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Client;

// One per authenticated workspace. Tracking can only read, never re-submit a command.
public sealed class ServiceOperationTracker(ServiceJournal journal, IServiceManagement api,
    Action<ServiceActionReport, MonitoringFrame> display, Action<Guid> unverified, Action<Guid> invalidPlan) : IDisposable
{
    private sealed class Watch
    {
        public ServiceVerificationScope? Scope;
        public uint? ServiceId;
        public int Failures;
        public DateTimeOffset Next;
        public ServiceActionReport? Observe;
    }

    private readonly Dictionary<Guid, Watch> _watch = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<Guid> _unverified = [];
    private bool _reading;

    public Guid[] Restore()
    {
        var ids = journal.Read();
        foreach (var id in ids) Track(id);
        return ids;
    }

    public void Register(Guid id, MonitoringFrame? before = null, uint? serviceId = null)
    {
        journal.Add(id);
        Track(id);
        _watch[id].ServiceId = serviceId;
        if (before != null && serviceId is uint target && before.Services.TryGetValue(target, out var service))
            _watch[id].Scope = ServiceVerificationPolicy.Capture(service, before.Services.Values, before.Samples, before.ServerNow);
    }

    public bool IsTracking(Guid id) => _watch.ContainsKey(id);
    public void Track(Guid id) => _watch.TryAdd(id, new());
    public ServiceVerificationScope? Scope(Guid id) => _watch.GetValueOrDefault(id)?.Scope;

    public void Observe(ServiceActionReport report)
    {
        var id = report.Result.OperationId;
        Track(id);
        _watch[id].Observe = report;
    }

    public void Finish(Guid id)
    {
        var watched = _watch.Remove(id);
        if (_unverified.Remove(id) || watched) journal.Remove(id);
    }

    public async Task Poll(IDesktopAdminSession session, MonitoringFrame frame)
    {
        if (_reading || frame.Source == MonitoringSource.Offline || !ReferenceEquals(session, api)) return;
        _reading = true;
        var token = _stop.Token;
        bool Current() => !token.IsCancellationRequested && session.Generation == frame.Generation &&
            session.Permissions.Contains("operations.read.own") && session.Permissions.Contains("services.read") &&
            (api.ControlTarget == null || session.Permissions.Contains("agents.read")) &&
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
                if (details.Result.OperationId != id || details.Plan.Agent != api.ControlTarget ||
                    watch.ServiceId.HasValue && details.Plan.ServiceId != watch.ServiceId ||
                    details.Plan.Targets.Any(t => !api.AllowsServiceGroup(t.GroupId)))
                {
                    _watch.Remove(id);
                    _unverified.Add(id);
                    unverified(id);
                    continue;
                }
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
