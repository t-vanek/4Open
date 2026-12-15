using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FourOpen.Admin.Client;

public static class BrowserLogin
{
    internal const string Redirect = "http://127.0.0.1:49174/callback/";
    internal static Uri Endpoint(Uri server, string path)
    {
        if (!server.IsAbsoluteUri || server.Scheme != "https" || server.UserInfo.Length != 0 ||
            server.AbsolutePath != "/" || server.Query.Length != 0 || server.Fragment.Length != 0)
            throw new ArgumentException("Expected an HTTPS server origin.", nameof(server));
        return new(server, path);
    }

    private static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static (Uri Url, string State, string Verifier) Begin(Uri server)
    {
        var verifier = Encode(RandomNumberGenerator.GetBytes(32));
        var challenge = Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Encode(RandomNumberGenerator.GetBytes(32));
        return (Endpoint(server, "/connect/authorize?response_type=code&client_id=4openadmin&scope=openid%20control%20offline_access" +
            $"&redirect_uri={Uri.EscapeDataString(Redirect)}&code_challenge_method=S256&code_challenge={challenge}&state={state}"),
            state, verifier);
    }

    internal sealed class Grant(string access, string refresh, TimeSpan lifetime)
    {
        internal readonly string Access = access;
        internal readonly string Refresh = refresh;
        internal readonly TimeSpan Lifetime = lifetime;
    }

    internal static async Task<Grant> ExchangeAsync(HttpClient client, Uri server, string verifier, string code, CancellationToken token)
        => await Request(client, server, new()
        {
            ["grant_type"] = "authorization_code", ["redirect_uri"] = Redirect,
            ["code_verifier"] = verifier, ["code"] = code
        }, token);

    internal static Task<Grant> RefreshAsync(HttpClient client, Uri server, Grant current, CancellationToken token)
        => Request(client, server, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = current.Refresh }, token);

    private static async Task<Grant> Request(HttpClient client, Uri server, Dictionary<string,string> values, CancellationToken token)
    {
        values.Add("client_id", "4openadmin");
        using var form = new FormUrlEncodedContent(values);
        using var response = await client.PostAsync(Endpoint(server, "/connect/token"), form, token);
        response.EnsureSuccessStatusCode();
        using var data = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
        var json = data.RootElement;
        return new(json.GetProperty("access_token").GetString() ?? throw new InvalidDataException(),
            json.GetProperty("refresh_token").GetString() ?? throw new InvalidDataException(),
            TimeSpan.FromSeconds(json.GetProperty("expires_in").GetDouble()));
    }

    public static async Task<string> SignInAsync(Uri server, CancellationToken token = default)
        => (await AuthorizeAsync(server, token)).Access;

    internal static async Task<Grant> AuthorizeAsync(Uri server, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var (url, state, verifier) = Begin(server);
        using var listener = new HttpListener();
        listener.Prefixes.Add(Redirect);
        token.ThrowIfCancellationRequested();
        try { listener.Start(); }
        catch (Exception ex) when (ex is HttpListenerException or InvalidOperationException)
        { throw new ControlException("CallbackUnavailable"); }
        token.ThrowIfCancellationRequested();
        using var browser = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
        while (true)
        {
            var callback = await listener.GetContextAsync().WaitAsync(timeout.Token);
            var query = callback.Request.QueryString;
            if (query["state"] != state || callback.Request.HttpMethod != "GET")
            {
                callback.Response.StatusCode = 400;
                callback.Response.Close();
                continue;
            }
            callback.Response.Headers.Add("Cache-Control", "no-store");
            callback.Response.Headers.Add("Referrer-Policy", "no-referrer");
            callback.Response.Close(Encoding.UTF8.GetBytes("4OpenAdmin - return to the application."), false);
            if (query["code"] is not { Length: > 0 } code) throw new UnauthorizedAccessException();
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            return await ExchangeAsync(client, server, verifier, code, timeout.Token);
        }
    }
}
