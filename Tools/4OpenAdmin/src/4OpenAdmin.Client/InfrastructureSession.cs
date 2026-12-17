using System.Net;
using System.Net.Http.Json;

namespace FourOpen.Admin.Client;

public sealed class InfrastructureSession : IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _issuer;
    private BrowserLogin.Grant _grant;
    private DateTimeOffset _refresh;
    public GameHostClient GameHosts { get; }

    private InfrastructureSession(Uri issuer, BrowserLogin.Grant grant)
    {
        _issuer = issuer;
        _grant = grant;
        _refresh = DateTimeOffset.UtcNow + grant.Lifetime - TimeSpan.FromMinutes(1);
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = BrowserLogin.Endpoint(issuer, "/infrastructure/v1/"),
            Timeout = TimeSpan.FromSeconds(15)
        };
        GameHosts = new((request, token) => Send(request, HttpCompletionOption.ResponseHeadersRead, token));
    }

    public static async Task<InfrastructureSession> SignIn(Uri issuer, string login, string password, string otp, CancellationToken token)
    {
        using var client = NativeLogin.NewClient();
        var pending = NativeLogin.AuthorizeAsync(client, issuer, login, password, otp, token);
        password = otp = "";
        return new(issuer, await pending);
    }

    // Both APIs share one grant. The UI serializes requests, including refresh token rotation.
    private async Task<HttpResponseMessage> Send(HttpRequestMessage request, HttpCompletionOption completion,
        CancellationToken token)
    {
        if (DateTimeOffset.UtcNow >= _refresh)
        {
            _grant = await BrowserLogin.RefreshAsync(_http, _issuer, _grant, token);
            _refresh = DateTimeOffset.UtcNow + _grant.Lifetime - TimeSpan.FromMinutes(1);
        }
        request.Headers.Authorization = new("Bearer", _grant.Access);
        return await _http.SendAsync(request, completion, token);
    }

    public async Task<string> Request(string path, CancellationToken token, bool write = false, object? body = null)
    {
        if (path.Length == 0 || path.Contains("..") || path.StartsWith('/') ||
            path.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '?' or '=' or '-')))
            throw new ArgumentException("Expected a relative infrastructure path");
        using var request = new HttpRequestMessage(write ? HttpMethod.Post : HttpMethod.Get, path);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await Send(request, HttpCompletionOption.ResponseContentRead, token);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException();
        var text = await response.Content.ReadAsStringAsync(token);
        if (!response.IsSuccessStatusCode)
        {
            var reason = $"HTTP {(int)response.StatusCode}";
            if (response.Content.Headers.ContentType?.MediaType == "application/json" &&
                System.Text.Json.Nodes.JsonNode.Parse(text) is System.Text.Json.Nodes.JsonObject failure &&
                failure["error"]?.ToString() is { } message)
                reason += " " + string.Concat(message.Where(c => !char.IsControl(c)));
            throw new HttpRequestException(reason);
        }
        return text;
    }

    public void Dispose() => _http.Dispose();
}
