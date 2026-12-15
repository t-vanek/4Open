using System.Threading.Channels;

namespace FourOpen.Admin.Client;

public enum AdminLogLevel { Debug, Information, Warning, Error }
public enum AdminLogEvent
{
    Connecting, Authenticated, SessionReady, ConnectionFailed, SessionEnded, CleanupFailed,
    RequestQueued, RequestShared, RequestStarted, RequestSucceeded, RequestFailed,
    RequestRejected, QueueFull, RequestCancelled, EventDropped, HandlerFailed,
    ProbeStarted, ProbeSucceeded, ProbeDisabled, WriteUnconfirmed
}
public enum AdminQuery { Services, PreVersions, Extension, SetAutoStart }

// Deliberately no free-form text, request objects, exceptions, endpoints or packet contents.
public sealed record AdminLogEntry(DateTimeOffset Timestamp, Guid SessionId,
    AdminLogLevel Level, AdminLogEvent Event, AdminErrorCode? Error = null,
    long? RequestId = null, AdminQuery? Query = null, TimeSpan? Duration = null);

/// <summary>Optional application-owned log. Dispose after sessions to drain accepted entries.
/// The sink runs sequentially on a separate worker and must eventually return.</summary>
public sealed class AdminLog : IAsyncDisposable
{
    private static readonly AsyncLocal<object?> Running = new();
    private readonly object _identity = new();
    private readonly Channel<AdminLogEntry> _queue;
    private readonly Task _worker;
    private readonly AdminLogLevel _minimum;
    private long _dropped, _failures;

    public AdminLog(Func<AdminLogEntry, ValueTask> write,
        AdminLogLevel minimum = AdminLogLevel.Information, int capacity = 256)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        if (!Enum.IsDefined(minimum)) throw new ArgumentOutOfRangeException(nameof(minimum));
        _minimum = minimum;
        _queue = Channel.CreateBounded<AdminLogEntry>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        _worker = Task.Run(() => ConsumeAsync(write));
    }

    public long DroppedCount => Interlocked.Read(ref _dropped);
    public long WriteFailures => Interlocked.Read(ref _failures);

    internal void Emit(Guid sessionId, AdminLogLevel level, AdminLogEvent kind,
        AdminErrorCode? error = null, long? requestId = null,
        AdminQuery? query = null, TimeSpan? duration = null)
    {
        if (level < _minimum) return;
        // Never wait or invoke a user sink while the session gate is held.
        if (!_queue.Writer.TryWrite(new(DateTimeOffset.UtcNow, sessionId, level, kind,
            error, requestId, query, duration)))
            Interlocked.Increment(ref _dropped);
    }

    private async Task ConsumeAsync(Func<AdminLogEntry, ValueTask> write)
    {
        Running.Value = _identity;
        await foreach (var entry in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { await write(entry).ConfigureAwait(false); }
            catch (Exception) { Interlocked.Increment(ref _failures); }
        }
    }

    public ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        // A sink may request shutdown, but cannot await its own worker.
        return Running.Value == _identity ? ValueTask.CompletedTask : new(_worker);
    }
}
