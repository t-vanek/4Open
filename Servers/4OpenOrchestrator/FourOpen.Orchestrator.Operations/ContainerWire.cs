using System.Net.Sockets;

namespace FourOpen.Containers;

internal sealed record ContainerState(Guid Identity, [property: System.Text.Json.Serialization.JsonRequired] bool Running);

internal static class ContainerWire
{
    internal static readonly IReadOnlyList<string> Services =
        Array.AsReadOnly(new[] { "worldsvr", "mapsvr", "loginsvr", "patchsvr", "logsvr" });
    // Shared mapping for the observer and the opt-in agent helper. Local control keeps its own allowlist.
    internal static string? ObserverService(uint address)
    {
        uint group = address >> 16;
        uint number = address & 255;
        if (group > 255 || number == 0) return null;
        var kind = (address >> 8) & 255;
        var name = kind switch
        {
            2 when group == 0 => "loginsvr",
            3 when group > 0 => "worldsvr",
            4 when group > 0 => "mapsvr",
            5 when group == 0 && number == 1 => "patchsvr",
            7 when group == 0 => "logsvr",
            _ => null
        };
        if (name == null || number == 1 && group <= 1) return name;
        return FormattableString.Invariant($"{name}-{group}-{number}");
    }

    internal const string ObserverPath = "/run/4open-observer/patch.sock";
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
