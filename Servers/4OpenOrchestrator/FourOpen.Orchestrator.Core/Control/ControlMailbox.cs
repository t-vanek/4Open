namespace FourOpen.Orchestrator.Core.Control;

/// <summary>In-process access to the single owner of the game connections and managed processes.</summary>
public sealed class ControlMailbox
{
    private volatile Func<Action<ControlService>, bool>? _post;
    private volatile bool _autoStart;
    public AutoStartGate Reservations { get; } = new();
    public Action<long, System.Diagnostics.Activity?>? OnDequeued { get; init; }
    public bool AutoStart { get => _autoStart; set => _autoStart = value; }

    // Only the monitoring loop waits for startup. Commands must still fail immediately
    // when the worker is unavailable, stopping or saturated.
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task WaitForStartupAsync(CancellationToken token) => _started.Task.WaitAsync(token);

    internal void Attach(Func<Action<ControlService>, bool>? post)
    {
        _post = post;
        if (post != null) _started.TrySetResult();
    }

    public async Task<T> ExecuteAsync<T>(Func<ControlService, T> action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = System.Diagnostics.Activity.Current;
        var queued = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_post?.Invoke(service =>
        {
            if (token.IsCancellationRequested) { completion.TrySetCanceled(token); return; }
            try
            {
                OnDequeued?.Invoke(queued, caller);
                completion.TrySetResult(action(service));
            }
            catch (Exception ex) { completion.TrySetException(ex); }
        }) != true) throw new InvalidOperationException("Control worker is unavailable or busy.");
        return await completion.Task.WaitAsync(token);
    }
}
