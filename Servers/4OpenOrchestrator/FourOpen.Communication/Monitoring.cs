using System.Buffers.Binary;
using System.Text.Json;

namespace FourOpen.Communication;

public sealed record MapRegistration(byte ServerId, uint Players, long Generation, byte[] Channels);
public sealed record Metrics(uint Connections, long? Accepted = null, long Rejected = 0,
    uint? Players = null, uint? ActiveUsers = null, MapRegistration[]? Maps = null);
public sealed record MonitorMessage(int Version, Guid RequestId, string Service, Metrics? Result);

// A bounded, single request per authenticated channel. The handler never sees the underlying socket.
public static class MonitorProtocol
{
    private static async Task Send(Stream stream, MonitorMessage message, CancellationToken token)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message);
        var header = new byte[8];
        "4OPN"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), body.Length);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(body, token);
    }

    private static async Task<MonitorMessage> Receive(Stream stream, string service, CancellationToken token)
    {
        var header = new byte[8];
        await stream.ReadExactlyAsync(header, token);
        int size = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
        if (!header.AsSpan(0, 4).SequenceEqual("4OPN"u8) || size is < 1 or > 2048) throw new IOException("Invalid frame");
        var body = new byte[size];
        await stream.ReadExactlyAsync(body, token);
        try
        {
            var message = JsonSerializer.Deserialize<MonitorMessage>(body);
            if (message is not { Version: 1 } || message.RequestId == Guid.Empty || message.Service != service)
                throw new IOException("Invalid message");
            return message;
        }
        catch (JsonException ex) { throw new IOException("Invalid payload", ex); }
    }

    public static async Task<Metrics> Query(Stream stream, string service, CancellationToken token)
    {
        var request = new MonitorMessage(1, Guid.NewGuid(), service, null);
        await Send(stream, request, token);
        var response = await Receive(stream, service, token);
        return response.RequestId == request.RequestId && response.Result != null
            ? response.Result : throw new IOException("Unmatched reply");
    }

    public static async Task Respond(Stream stream, string service, Func<Metrics> handler, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        var request = await Receive(stream, service, limit.Token);
        if (request.Result != null) throw new IOException("Expected a query");
        await Send(stream, request with { Result = handler() }, limit.Token);
    }
}
