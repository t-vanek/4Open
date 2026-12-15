namespace FourOpen.Admin.Client;

// The transport owns the byte stream; the protocol alone defines frame boundaries.
internal sealed class Wire(ITransport transport, IAdminProtocol protocol, DiagnosticsState? diagnostics = null)
{
    internal DiagnosticsState Diagnostics { get; } = diagnostics ?? new();
    private readonly byte[] _buffer = new byte[8192];

    public async ValueTask<SessionInfo> LoginAsync(string user, ReadOnlyMemory<char> password,
        LoginMode mode, CancellationToken ct)
    {
        var login = protocol.EncodeLogin(user, password.Span, mode);
        try
        {
            await transport.ConnectAsync(ct).ConfigureAwait(false);
            await SendFrameAsync(login, ct).ConfigureAwait(false);
        }
        finally { Array.Clear(login); }

        return protocol.DecodeLogin(await ReceiveAsync(ct).ConfigureAwait(false), mode);
    }

    public void ValidateRequest(IRequest request, SessionInfo info) => protocol.ValidateRequest(request, info);

    public ValueTask SendAsync(IRequest request, CancellationToken ct) =>
        SendFrameAsync(protocol.EncodeRequest(request), ct);

    private async ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        await transport.SendAsync(frame, ct).ConfigureAwait(false);
        Interlocked.Increment(ref Diagnostics.FramesSent);
    }

    public async ValueTask<IAdminMessage> ReadMessageAsync(CancellationToken ct)
    {
        while (true)
        {
            var frame = await ReceiveAsync(ct).ConfigureAwait(false);
            if (protocol.DecodeMessage(frame) is { } update) return update;
        }
    }

    internal async ValueTask<byte[]> ReceiveAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (protocol.TryReadFrame(out var packet))
            {
                Interlocked.Increment(ref Diagnostics.FramesReceived);
                return packet;
            }
            var count = await transport.ReceiveAsync(_buffer, ct).ConfigureAwait(false);
            if (count == 0)
            {
                if (protocol.HasBufferedData) throw new InvalidDataException("Incomplete frame.");
                throw new EndOfStreamException("Remote closed the connection.");
            }
            protocol.Append(_buffer.AsSpan(0, count));
        }
    }
}
