namespace TControl.Server.Control;

/// <summary>In-process access to the single owner of the game connections and managed processes.</summary>
public sealed class ControlMailbox
{
    private volatile Func<Action<ControlService>, bool>? _post;
    private volatile bool _autoStart;
    public bool AutoStart { get => _autoStart; set => _autoStart = value; }
    internal void Attach(Func<Action<ControlService>, bool>? post) => _post = post;

    public async Task<T> ExecuteAsync<T>(Func<ControlService, T> action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_post?.Invoke(service =>
        {
            if (token.IsCancellationRequested) { completion.TrySetCanceled(token); return; }
            try { completion.TrySetResult(action(service)); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }) != true) throw new InvalidOperationException("Control worker is unavailable or busy.");
        return await completion.Task.WaitAsync(token);
    }
}
