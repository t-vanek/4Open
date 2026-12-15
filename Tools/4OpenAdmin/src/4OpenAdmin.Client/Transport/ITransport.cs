namespace FourOpen.Admin.Client;

/// <summary>
/// A single-use ordered byte stream. One reader and one writer may run concurrently.
/// SendAsync consumes the entire buffer before returning. ReceiveAsync may return a
/// partial read; zero on a non-empty buffer means EOF. Implementations must honor
/// cancellation, report I/O failures as IOException and unblock I/O on disposal.
/// </summary>
public interface ITransport : IAsyncDisposable
{
    bool IsConnected { get; }
    ValueTask ConnectAsync(CancellationToken cancellationToken = default);
    ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);
    ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);
    ValueTask DisconnectAsync(CancellationToken cancellationToken = default);
}
