using FourOpen.Orchestrator.Contracts.V2;
using System.Net;
using System.Text.Json;
using System.Web;
using FourOpen.Admin.Client.Discovery;

namespace FourOpen.Admin.Client;

/// <summary>First-party Orchestrator sign-in. No browser, web view or local callback listener.</summary>
public static class NativeLogin
{
    internal static HttpClient NewClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = true,
        CookieContainer = new CookieContainer()
    }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 65536 };

    public static async Task<AdminSessionV2> SignInAsync(DiscoveredServer server, string login,
        string password, string otp, CancellationToken token = default)
    {
        using var http = NewClient();
        var pending = AuthorizeAsync(http, server.Issuer, login, password, otp, token);
        password = otp = "";
        var grant = await pending;
        return await AdminSessionV2.ConnectWithRenewal(server.Issuer, grant, NewClient(), null, token);
    }

    public static async Task<AdminSessionV2> SignInInteractiveAsync(DiscoveredServer server, string login,
        string password, Func<CancellationToken, Task<string>> prompt, CancellationToken token = default,
        string? picture = null, string? answer = null, SelectAgentAsync? select = null, AgentTarget? initial = null)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        using var http = NewClient();
        var pending = AuthorizeAsync(http, server.Issuer, login, password, "", token, prompt, picture, answer);
        password = "";
        var grant = await pending;
        return await AdminSessionV2.ConnectWithRenewal(server.Issuer, grant, NewClient(), null, token, select, initial);
    }

    internal static async Task<BrowserLogin.Grant> AuthorizeAsync(HttpClient client, Uri issuer,
        string login, string password, string otp, CancellationToken token,
        Func<CancellationToken, Task<string>>? prompt = null, string? picture = null, string? captcha = null)
    {
        if (string.IsNullOrWhiteSpace(login) || login.Length > 50 || password.Length is 0 or > 256 ||
            otp.Length != 0 && (otp.Length != 6 || !otp.All(char.IsAsciiDigit)))
            throw new ControlException("InvalidCredentials");
        var (url, state, verifier) = BrowserLogin.Begin(issuer);
        using var challenge = new HttpRequestMessage(HttpMethod.Get, url);
        var protocol = prompt == null ? "1" : "2";
        challenge.Headers.Add("X-4OpenAdmin-Native", protocol);
        using var start = await client.SendAsync(challenge, token);
        if (start.StatusCode == HttpStatusCode.TooManyRequests) throw new ControlException("RateLimited");
        if (start.StatusCode != HttpStatusCode.OK || start.Content.Headers.ContentType?.MediaType != "application/json")
            throw new ControlException("NativeLoginUnavailable");
        using var doc = JsonDocument.Parse(await start.Content.ReadAsByteArrayAsync(token),
            new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("version", out var version) || version.GetRawText() != protocol ||
            !doc.RootElement.TryGetProperty("csrf", out var csrf) || csrf.ValueKind != JsonValueKind.String ||
            csrf.GetString() is not { Length: > 0 } proof)
            throw new ControlException("NativeLoginUnavailable");

        var args = HttpUtility.ParseQueryString(url.Query);
        var fields = args.AllKeys.ToDictionary(k => k!, k => args[k]!);
        fields["__RequestVerificationToken"] = proof;
        fields["operator"] = login;
        fields["password"] = password;
        fields["otp"] = otp;
        if (picture != null) { fields["picture"] = picture; fields["answer"] = captcha ?? ""; }
        password = otp = "";
        async Task<HttpResponseMessage> Post()
        {
            using var post = new HttpRequestMessage(HttpMethod.Post, BrowserLogin.Endpoint(issuer, "/connect/authorize"))
                { Content = new FormUrlEncodedContent(fields) };
            post.Headers.Add("X-4OpenAdmin-Native", protocol);
            fields.Remove("operator");
            fields.Remove("password");
            fields.Remove("otp");
            fields.Remove("answer"); fields.Remove("picture");
            try { return await client.SendAsync(post, token); }
            finally
            {
                post.Content.Dispose();
                post.Content = null;
            }
        }

        using var first = await Post();
        if (first.StatusCode != HttpStatusCode.Accepted || prompt == null)
            return await Finish(client, issuer, first, state, verifier, token);
        if (first.Content.Headers.ContentType?.MediaType != "application/json")
            throw new ControlException("InvalidAuthorizationResponse");
        using var step = JsonDocument.Parse(await first.Content.ReadAsByteArrayAsync(token),
            new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
        if (step.RootElement.ValueKind != JsonValueKind.Object ||
            !step.RootElement.TryGetProperty("challenge", out var handle) || handle.ValueKind != JsonValueKind.String ||
            handle.GetString() is not { Length: 64 } id || !id.All(char.IsAsciiHexDigit))
            throw new ControlException("InvalidAuthorizationResponse");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        var answer = await prompt(limit.Token).WaitAsync(limit.Token);
        if (answer.Length != 6 || !answer.All(char.IsAsciiDigit)) throw new ControlException("InvalidCredentials");
        fields["mfa_challenge"] = id;
        fields["otp"] = answer;
        answer = "";
        limit.Token.ThrowIfCancellationRequested();
        using var second = await Post();
        return await Finish(client, issuer, second, state, verifier, token);
    }

    private static async Task<BrowserLogin.Grant> Finish(HttpClient client, Uri issuer, HttpResponseMessage response,
        string state, string verifier, CancellationToken token)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new ControlException("InvalidCredentials");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            if (response.Headers.RetryAfter?.Delta is { } delay && delay.TotalSeconds is > 0 and <= 3600)
                throw new LoginChallenge(null, (int)delay.TotalSeconds);
            throw new ControlException("RateLimited");
        }
        if ((int)response.StatusCode == 428 && response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            if (json.RootElement.TryGetProperty("picture",out var field) && field.GetString() is { Length:32 } id && id.All(char.IsAsciiHexDigit))
                throw new LoginChallenge(id, 0);
            throw new ControlException("InvalidAuthorizationResponse");
        }
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable) throw new ControlException("Unavailable");

        // Consume the registered redirect as data only. Never follow it or send credentials to it.
        if (response.StatusCode != HttpStatusCode.Redirect || response.Headers.Location is not { IsAbsoluteUri: true } location ||
            location.GetLeftPart(UriPartial.Path) != BrowserLogin.Redirect || location.Fragment.Length != 0)
            throw new ControlException("InvalidAuthorizationResponse");
        var parameters = HttpUtility.ParseQueryString(location.Query);
        if (parameters["state"] != state || parameters["error"] != null ||
            parameters.GetValues("code") is not [{ Length: > 0 } code])
            throw new ControlException("InvalidAuthorizationResponse");
        return await BrowserLogin.ExchangeAsync(client, issuer, verifier, code, token);
    }
}
