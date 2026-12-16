using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Orchestrator.Core.Net;

/// <summary>
/// One socket — either an inbound manager (GM tool) peer or an outbound game-server peer. All control
/// traffic is <b>plaintext</b> (no cipher). The receive loop frames packets and hands each to
/// <c>onPacket</c> (which enqueues to the single batch task); a serialized send loop writes outbound
/// packets. Per-connection state (a <c>ManagerSession</c> or <c>ServerSession</c>) hangs off
/// <see cref="State"/>.
/// </summary>
public sealed class PacketConnection : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly Stream? _stream;
    private readonly ILogger _logger;
    private readonly PacketFramer _framer = new();
    private sealed record Outgoing(byte[] Bytes, TaskCompletionSource<PacketWriteOutcome>? Completion = null,
        CancellationToken Cancellation = default, Func<bool>? StillAllowed = null);
    public Guid LinkId { get; } = Guid.NewGuid();
    private readonly Channel<Outgoing> _sendQueue =
        Channel.CreateBounded<Outgoing>(new BoundedChannelOptions(256) { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();

    private Func<PacketConnection, byte[], ValueTask>? _onPacket;
    private Task? _sendLoop;
    private int _closed;

    public PacketConnection(Socket socket, ILogger logger, Stream? stream = null)
    {
        _socket = socket;
        _stream = stream;
        _logger = logger;
        RemoteEndPoint = socket.RemoteEndPoint as IPEndPoint;
    }

    public IPEndPoint? RemoteEndPoint { get; }

    /// <summary>Per-connection peer state (a <c>ManagerSession</c> or <c>ServerSession</c>).</summary>
    public object? State { get; set; }

    public void Send(byte[] packet)
    {
        if (!_sendQueue.Writer.TryWrite(new(packet))) Close(); // resync on reconnect instead of silently losing a frame
    }
    public void Send(PacketWriter writer) => Send(writer.ToArray());

    // A successful stream write cannot certify delivery to a game client.
    public Task<PacketWriteOutcome> WriteTracked(byte[] packet, CancellationToken token, Func<bool>? stillAllowed = null)
    {
        var completion = new TaskCompletionSource<PacketWriteOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (token.IsCancellationRequested || !_sendQueue.Writer.TryWrite(new(packet, completion, token, stillAllowed)))
            completion.TrySetResult(PacketWriteOutcome.NotSent);
        return completion.Task;
    }

    public void Close()
    {
        // Disconnect notifications may already be queued when shutdown closes every session.
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    public async Task RunAsync(Func<PacketConnection, byte[], ValueTask> onPacket, CancellationToken outerToken)
    {
        _onPacket = onPacket;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, outerToken);
        _sendLoop = SendLoopAsync(linked.Token);
        try
        {
            await ReceiveLoopAsync(linked.Token);
        }
        finally
        {
            await DisposeAsync();
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        while (!token.IsCancellationRequested)
        {
            int n;
            try
            {
                n = _stream is null ? await _socket.ReceiveAsync(buffer, SocketFlags.None, token)
                    : await _stream.ReadAsync(buffer, token);
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { break; }
            catch (IOException) { break; }
            catch (ObjectDisposedException) { break; }

            if (n == 0) break; // peer closed

            _framer.Append(buffer.AsSpan(0, n));

            try
            {
                while (_framer.TryReadPacket(out var packet))
                {
                    if (_onPacket is not null)
                        await _onPacket(this, packet);
                }
            }
            catch (InvalidDataException ex)
            {
                _logger.LogWarning(ex, "Dropping {Endpoint}: malformed framing.", RemoteEndPoint);
                return;
            }
        }
    }

    private async Task SendLoopAsync(CancellationToken token)
    {
        try
        {
            await foreach (var message in _sendQueue.Reader.ReadAllAsync(token))
            {
                if (message.Cancellation.IsCancellationRequested || message.StillAllowed?.Invoke() == false)
                {
                    message.Completion?.TrySetResult(PacketWriteOutcome.NotSent);
                    continue;
                }
                using var linked = message.Cancellation.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(token, message.Cancellation) : null;
                var cancellation = linked?.Token ?? token;
                try
                {
                    var packet = message.Bytes;
                    if (_stream != null) await _stream.WriteAsync(packet, cancellation);
                    else
                    {
                        int sent = 0;
                        while (sent < packet.Length)
                        {
                            int count = await _socket.SendAsync(packet.AsMemory(sent), SocketFlags.None, cancellation);
                            if (count == 0) throw new IOException("Socket closed during write.");
                            sent += count;
                        }
                    }
                    message.Completion?.TrySetResult(PacketWriteOutcome.Sent);
                }
                catch
                {
                    message.Completion?.TrySetResult(PacketWriteOutcome.Unknown);
                    throw;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            _sendQueue.Writer.TryComplete();
            while (_sendQueue.Reader.TryRead(out var pending)) pending.Completion?.TrySetResult(PacketWriteOutcome.NotSent);
            Close();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;

        _sendQueue.Writer.TryComplete();
        _cts.Cancel();
        if (_sendLoop is not null)
        {
            try { await _sendLoop; } catch { }
        }

        else while (_sendQueue.Reader.TryRead(out var pending)) pending.Completion?.TrySetResult(PacketWriteOutcome.NotSent);

        try { _socket.Shutdown(SocketShutdown.Both); } catch { }
        if (_stream is not null) await _stream.DisposeAsync();
        _socket.Dispose();
        _cts.Dispose();
    }
}

public enum PacketWriteOutcome { NotSent, Sent, Unknown }
