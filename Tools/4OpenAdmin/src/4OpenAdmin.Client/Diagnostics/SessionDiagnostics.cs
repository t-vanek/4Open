using System.Diagnostics;

namespace FourOpen.Admin.Client;

public sealed record RequestStatistics(long Accepted, long Shared, long Rejected,
    long Succeeded, long Failed, long Cancelled, int Pending, TimeSpan? LastDuration);

public sealed record SessionDiagnostics(Guid SessionId, DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt, SessionEnd? EndReason, AdminErrorCode? TerminalError,
    long FramesSent, long FramesReceived, RequestStatistics Requests,
    long EventsPublished, long DeliveriesDropped, long HandlerFailures)
{
    public long ProbesStarted { get; init; }
    public DateTimeOffset? LastProbeSuccess { get; init; }
    public AdminErrorCode? ProbeDisabledBy { get; init; }
}

internal sealed class DiagnosticsState(AdminLog? log = null)
{
    internal Guid Id { get; } = Guid.NewGuid();
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly long _start = Stopwatch.GetTimestamp();
    private DateTimeOffset? _endedAt;
    private SessionEnd? _reason;
    private AdminErrorCode? _error;
    internal long ProbesStarted;
    internal DateTimeOffset? LastProbeSuccess;
    internal AdminErrorCode? ProbeDisabledBy;
    // The wire and subscriber workers run outside the session gate.
    internal long FramesSent, FramesReceived, EventsPublished, DeliveriesDropped, HandlerFailures;

    internal void Emit(AdminLogLevel level, AdminLogEvent kind, AdminErrorCode? error = null,
        long? requestId = null, AdminQuery? query = null, TimeSpan? duration = null) =>
        log?.Emit(Id, level, kind, error, requestId, query, duration);

    internal TimeSpan Elapsed => Stopwatch.GetElapsedTime(_start);

    internal void End(SessionEnd reason, Exception error)
    {
        _endedAt = DateTimeOffset.UtcNow;
        _reason = reason;
        _error = reason == SessionEnd.Disposed ? null : AdminErrors.Classify(error);
        var level = reason switch
        {
            SessionEnd.Disposed => AdminLogLevel.Information,
            SessionEnd.RemoteClosed => AdminLogLevel.Warning,
            _ => AdminLogLevel.Error
        };
        Emit(level, AdminLogEvent.SessionEnded, _error, duration: Elapsed);
    }

    // Called with the session gate held, including after disposal.
    internal SessionDiagnostics Snapshot(RequestStatistics requests) =>
        new(Id, _startedAt, _endedAt, _reason, _error,
            Interlocked.Read(ref FramesSent), Interlocked.Read(ref FramesReceived), requests,
            Interlocked.Read(ref EventsPublished), Interlocked.Read(ref DeliveriesDropped),
            Interlocked.Read(ref HandlerFailures))
        {
            ProbesStarted = ProbesStarted,
            LastProbeSuccess = LastProbeSuccess,
            ProbeDisabledBy = ProbeDisabledBy
        };
}
