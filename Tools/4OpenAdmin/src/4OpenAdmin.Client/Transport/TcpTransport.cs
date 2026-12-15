using System.Net.Sockets;

namespace FourOpen.Admin.Client;

/// <summary>Plain TCP. Use a trusted network or tunnel for the manager protocol.</summary>
public sealed class TcpTransport(ControlEndpoint endpoint) : ITransport
{
    private readonly TcpClient _client = new();
    private NetworkStream? _stream;
    private int _started;

    public bool IsConnected => _stream is not null && _client.Connected;

    public async ValueTask ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("Transport already used.");
        try
        {
            await _client.ConnectAsync(endpoint.Host, endpoint.Port, cancellationToken).ConfigureAwait(false);
            _stream = _client.GetStream();
        }
        catch (SocketException error)
        {
            throw new IOException("Cannot connect to Control.", error);
        }
    }

    private NetworkStream Stream => _stream ?? throw new InvalidOperationException("Transport disconnected.");

    public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
        Stream.WriteAsync(data, cancellationToken);

    public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var count = await Stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (count == 0 && !buffer.IsEmpty) await DisposeAsync().ConfigureAwait(false);
        return count;
    }

    public ValueTask DisconnectAsync(CancellationToken cancellationToken = default) => DisposeAsync();

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _started, 1);
        _stream = null;
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}
