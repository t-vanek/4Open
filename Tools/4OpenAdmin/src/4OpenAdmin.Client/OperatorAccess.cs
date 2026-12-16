using System.Net;
using System.Net.Http.Json;
using FourOpen.Admin.Client.Discovery;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Client;

public sealed class LoginChallenge(string? picture, int wait) : Exception("LoginChallenge")
{
    public string? Picture => picture;
    public int WaitSeconds => wait;
}

public static class OperatorAccess
{
    public static Uri Picture(DiscoveredServer server, string id) =>
        id.Length == 32 && id.All(char.IsAsciiHexDigit) && server.Issuer.Scheme == "https"
            ? BrowserLogin.Endpoint(server.Issuer,"/account/picture/" + id)
            : throw new ControlException("InvalidAuthorizationResponse");

    public static async Task<RecoveryReply> RecoverAsync(DiscoveredServer server, RecoveryRequest request, CancellationToken ct)
    {
        if (server.Issuer.Scheme != "https") throw new ControlException("InvalidConfiguration");
        using var http = NativeLogin.NewClient();
        using var post = new HttpRequestMessage(HttpMethod.Post, BrowserLogin.Endpoint(server.Issuer,"/account/recovery"))
            { Content = JsonContent.Create(request) };
        post.Headers.Add("X-4OpenAdmin-Native","2");
        using var response = await http.SendAsync(post, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new ControlException("RateLimited");
        if (response.StatusCode != HttpStatusCode.OK) throw new ControlException("Unavailable");
        return await response.Content.ReadFromJsonAsync<RecoveryReply>(ct) ?? throw new ControlException("Unavailable");
    }
}

public interface IOperatorSecurity
{
    bool SupportsSecurity { get; }
    Task<SecurityPage> SecurityAsync(SecurityQuery request, CancellationToken token = default);
}
