namespace TMap.Server;

// Only this process can attest that its final SQL save barrier ran after the batch reader finished.
public sealed class MapShutdown
{
    private volatile bool _failed;
    private volatile bool _flushed;
    public bool Confirmed => _flushed && !_failed;

    public void RecordFailure() => _failed = true;

    public async Task Flush(Func<Task> saveAll, bool hasSqlQueue, CancellationToken stoppingToken)
    {
        await saveAll();
        _flushed = hasSqlQueue && stoppingToken.IsCancellationRequested;
    }
}
