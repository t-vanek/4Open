using System.Net.Sockets;
using System.Text.Json;
using FourOpen.Communication.GameHost;

namespace FourOpen.Game.Lab;

// The Agent cannot supply a path, an image or a Docker command to the helper.
internal static class LocalController
{
    internal static async Task<ServiceObservation> ObserveAsync(CancellationToken token) =>
        await Request<ServiceObservation>(new { Action = "observe" }, token);

    internal static async Task<bool> RestartAsync(HostRestart command, DateTimeOffset deadline, CancellationToken token)
    {
        var route = command.Target;
        return await Request<bool>(new
        {
            Action = "restart", route.ContainerId, route.ProcessId, route.Generation, route.Digest,
            ServiceId = route.Service.Id,
            DeadlineUnixMs = Math.Min(deadline.ToUnixTimeMilliseconds(), command.ExpiresAt.ToUnixTimeMilliseconds())
        }, token);
    }

    private static async Task<T> Request<T>(object value, CancellationToken token)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint("/adapter/control.sock"), token);
        await using var stream = new NetworkStream(socket);
        await stream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(value), token);
        await stream.WriteAsync("\n"u8.ToArray(), token);
        byte[] response = new byte[4096];
        int used = 0;
        while (used < response.Length)
        {
            int read = await stream.ReadAsync(response.AsMemory(used), token);
            if (read == 0) break;
            used += read;
            if (response[used - 1] == '\n')
                return JsonSerializer.Deserialize<T>(response.AsSpan(0, used))
                    ?? throw new InvalidDataException("Local controller unavailable.");
        }
        throw new InvalidDataException("Incomplete local response.");
    }
}
