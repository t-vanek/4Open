using System.Threading.Channels;

namespace FourOpen.Admin.Client;

/// <summary>A bounded, full-duplex pair for simulations and tests without sockets.</summary>
public sealed class InMemoryTransport : ITransport
{
    private readonly Channel<byte[]> _inbound;
    private readonly Channel<byte[]> _outbound;
    private ReadOnlyMemory<byte> _remaining;
    private int _state; // 0 new, 1 open, 2 closed

    private InMemoryTransport(Channel<byte[]> inbound, Channel<byte[]> outbound) =>
        (_inbound, _outbound) = (inbound, outbound);

    public static (InMemoryTransport Client, InMemoryTransport Server) CreatePair(int capacity = 16)
    {
        var requests = Channel.CreateBounded<byte[]>(capacity);
        var responses = Channel.CreateBounded<byte[]>(capacity);
        return (new(responses, requests), new(requests, responses));
    }

    public bool IsConnected => Volatile.Read(ref _state) == 1;

    public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            throw new InvalidOperationException("Transport already used.");
        return ValueTask.CompletedTask;
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        try
        {
            while (!data.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = Math.Min(8192, data.Length);
                // The caller may immediately clear or reuse the source buffer.
                await _outbound.Writer.WriteAsync(data[..count].ToArray(), cancellationToken).ConfigureAwait(false);
                data = data[count..];
            }
        }
        catch (ChannelClosedException ex) { throw new IOException("Peer disconnected.", ex); }
    }

    public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty) return 0;
        if (_remaining.IsEmpty)
        {
            try { _remaining = await _inbound.Reader.ReadAsync(cancellationToken).ConfigureAwait(false); }
            catch (ChannelClosedException)
            {
                await DisposeAsync().ConfigureAwait(false);
                return 0;
            }
        }
        int count = Math.Min(buffer.Length, _remaining.Length);
        _remaining[..count].CopyTo(buffer);
        _remaining = _remaining[count..];
        return count;
    }

    private void EnsureOpen()
    {
        if (!IsConnected) throw new InvalidOperationException("Transport disconnected.");
    }

    public ValueTask DisconnectAsync(CancellationToken cancellationToken = default) => DisposeAsync();

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _state, 2) != 2)
        {
            _inbound.Writer.TryComplete();
            _outbound.Writer.TryComplete();
        }
        return ValueTask.CompletedTask;
    }
}
