using System.Net.Sockets;

namespace FourOpen.Containers;

internal sealed record ContainerState(Guid Identity, bool Running);

internal static class ContainerWire
{
    internal const string SocketPath = "/run/4open/control.sock";

    internal static HttpClient Connect(string path) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectCallback = async (_, token) =>
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); throw; }
        }
    })
    {
        BaseAddress = new Uri("http://localhost/"),
        Timeout = TimeSpan.FromSeconds(55),
        MaxResponseContentBufferSize = 1024 * 1024
    };
}
