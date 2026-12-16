using FourOpen.Orchestrator.Contracts.V2;
using System.Net;
using System.Text;
using System.Web;
using FourOpen.Admin.Client.Discovery;

namespace FourOpen.Admin.Client.Tests;

public sealed class DiscoveryTests
{
    private const string Origin = "https://control.example.org/";
    private const string Metadata = """
        {
          "issuer":"https://control.example.org/",
          "authorization_endpoint":"https://control.example.org/connect/authorize",
          "token_endpoint":"https://control.example.org/connect/token",
          "code_challenge_methods_supported":["S256"],
          "scopes_supported":["control","offline_access","openid"]
        }
        """;
    private static readonly ServerProfile Production = new("Produkce", [Origin]);
    private static readonly ServerProfile Test = new("Test", ["https://test.example.org/"]);

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(reply(request));
    }

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK)
        { Content = new StringContent(text, Encoding.UTF8, "application/json") };

    private static ControlServerResolver Resolver(HttpClient http, DiscoveryOptions? config = null,
        Func<string, CancellationToken, Task<ControlServerResolver.Target[]>>? dns = null, int timeoutMs = 3000)
        => new(config ?? new([Production]), http, dns ?? ((_, _) => throw new InvalidOperationException()),
            TimeSpan.FromMilliseconds(timeoutMs));

    [Fact]
    public async Task TrustedInstancesAreCopiedAndAmbiguousNamesOrIdsRejected()
    {
        var a = new AgentChoice(new("lab", Guid.NewGuid(), 1281), "Praha");
        var b = new AgentChoice(new("lab", Guid.NewGuid(), 1282), "Brno");
        using var http = new HttpClient(new Handler(_ => Json(Metadata)));
        var profile = Production with { Instances = [a, b] };
        var resolver = Resolver(http, new([profile]));
        profile.Instances[0] = b;
        var server = (await resolver.DiscoverAsync()).Server!;
        Assert.Equal(a, server.Instances[0]);
        foreach (var invalid in new[] { b with { Name = "praha" }, b with { Target = a.Target },
            b with { Target = b.Target with { EnvironmentId = "prod" } } })
            Assert.Throws<DiscoveryException>(() => Resolver(http, new([Production with { Instances = [a, invalid] }])));
    }

    [Fact]
    public async Task MultipleProfilesRequireSelectionBeforeAnyRequest()
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Origin + ".well-known/openid-configuration", request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            return Json(Metadata);
        }));
        var resolver = Resolver(http, new([Production, Test]));
        Assert.Null((await resolver.DiscoverAsync()).Server);
        Assert.Equal(DiscoveryError.ProfileNotFound,
            (await Assert.ThrowsAsync<DiscoveryException>(() => resolver.DiscoverAsync("unknown"))).Reason);
        Assert.Equal(0, calls);
        Assert.Equal("Produkce", (await resolver.DiscoverAsync("produkce")).Server!.Name);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(HttpRequestError.SecureConnectionError, DiscoveryError.Tls)]
    [InlineData(HttpRequestError.NameResolutionError, DiscoveryError.Dns)]
    [InlineData(HttpRequestError.ConnectionError, DiscoveryError.Unavailable)]
    public async Task DefaultFailureDoesNotTryAnotherEnvironment(HttpRequestError error, DiscoveryError reason)
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            calls++;
            Assert.Equal("control.example.org", request.RequestUri!.Host);
            throw new HttpRequestException(error);
        }));
        var resolver = Resolver(http, new([Test, Production], "Produkce"));
        Assert.Equal(reason, (await Assert.ThrowsAsync<DiscoveryException>(() => resolver.DiscoverAsync())).Reason);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("http://control.example.org/")]
    [InlineData("https://user@control.example.org/")]
    [InlineData("https://control.example.org/other")]
    [InlineData("https://control.example.org/?debug=true")]
    [InlineData("https://control.example.org/#test")]
    public void RejectsNonOrigin(string value)
        => Assert.Equal(DiscoveryError.Configuration, Assert.Throws<DiscoveryException>(
            () => new ControlServerResolver(new([new("Prod", [value])]))).Reason);

    [Fact]
    public void ManagedPolicyRequiresAnAbsoluteReadableAndUnambiguousFile()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"Profiles":[{"Name":"A","Issuers":["https://a.example/"]}]}""");
            Assert.Equal("A", new ControlServerResolver(DiscoveryOptions.Load(path)).DefaultProfile);
            File.WriteAllText(path, """{"Profiles":[],"Profiles":[]}""");
            Assert.Throws<DiscoveryException>(() => DiscoveryOptions.Load(path));
            Assert.Throws<DiscoveryException>(() => DiscoveryOptions.Load("config.json"));
        }
        finally { File.Delete(path); }
        Assert.Throws<DiscoveryException>(() => DiscoveryOptions.Load(path));
    }

    [Theory]
    [InlineData("issuer", "unrecognized")]
    [InlineData("control.example.org/\"", "control.example.org\"")]
    [InlineData("control.example.org/connect/token", "other.example.org/connect/token")]
    [InlineData("connect/authorize", "login")]
    [InlineData("S256", "plain")]
    [InlineData("offline_access", "email")]
    [InlineData("openid", "profile")]
    [InlineData("\"control\"", "\"read\"")]
    [InlineData("{", "{\"issuer\":false,")]
    public async Task RequiresExactServerMetadata(string before, string after)
    {
        using var http = new HttpClient(new Handler(_ => Json(Metadata.Replace(before, after))));
        Assert.Equal(DiscoveryError.InvalidMetadata, (await Assert.ThrowsAsync<DiscoveryException>(
            () => Resolver(http).DiscoverAsync())).Reason);
    }

    [Fact]
    public async Task RejectsMetadataRedirect()
    {
        using var http = new HttpClient(new Handler(_ => new(HttpStatusCode.Redirect)));
        Assert.Equal(DiscoveryError.InvalidMetadata, (await Assert.ThrowsAsync<DiscoveryException>(
            () => Resolver(http).DiscoverAsync())).Reason);
    }

    private static DiscoveryOptions Srv => new([new("Cluster", [Origin, "https://backup.example.org/"], "ops.example.org")]);

    [Fact]
    public async Task SrvSelectsAllowedHostAndPortWithinHighestPriorityTier()
    {
        using var http = new HttpClient(new Handler(r =>
        {
            Assert.Equal("control.example.org", r.RequestUri!.Host);
            return Json(Metadata);
        }));
        var resolver = Resolver(http, Srv, (name, _) =>
        {
            Assert.Equal("_4openadmin._tcp.ops.example.org.", name);
            return Task.FromResult<ControlServerResolver.Target[]>([
                new("foreign.example.org", 443, 0, 3), new("backup.example.org", 443, 20, 2),
                new("CONTROL.example.org", 443, 10, 1)]);
        });
        Assert.Equal(new Uri(Origin), (await resolver.DiscoverAsync()).Server!.Issuer);
    }

    [Fact]
    public async Task UntrustedSrvCannotTriggerHttp()
    {
        using var http = new HttpClient(new Handler(_ => throw new InvalidOperationException()));
        var resolver = Resolver(http, Srv, (_, _) => Task.FromResult<ControlServerResolver.Target[]>([
            new("control.example.org", 7443, 0, 1), new("other.example.org", 443, 1, 1)]));
        Assert.Equal(DiscoveryError.UntrustedTarget,
            (await Assert.ThrowsAsync<DiscoveryException>(() => resolver.DiscoverAsync())).Reason);
    }

    [Fact]
    public async Task TimeoutAndUserCancellationAreDistinct()
    {
        using var http = new HttpClient(new Handler(_ => throw new InvalidOperationException()));
        var resolver = Resolver(http, Srv, async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return [];
        }, 30);
        Assert.Equal(DiscoveryError.Timeout, (await Assert.ThrowsAsync<DiscoveryException>(
            () => resolver.DiscoverAsync())).Reason);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolver.DiscoverAsync(cancellationToken: stop.Token));
    }

    [Theory]
    [InlineData("text/html", "<html>legacy</html>")]
    [InlineData("application/json", """{"version":2,"csrf":"proof"}""")]
    [InlineData("application/json", """{"version":1}""")]
    public async Task NoCredentialPostWithoutNativeChallenge(string contentType, string challenge)
    {
        using var http = new HttpClient(new Handler(r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Equal("1", Assert.Single(r.Headers.GetValues("X-4OpenAdmin-Native")));
            Assert.DoesNotContain("private-test-value", r.RequestUri!.Query);
            return new(HttpStatusCode.OK) { Content = new StringContent(challenge, Encoding.UTF8, contentType) };
        }));
        var ex = await Assert.ThrowsAsync<ControlException>(() =>
            NativeLogin.AuthorizeAsync(http, new(Origin), "user", "private-test-value", "", default));
        Assert.Equal("NativeLoginUnavailable", ex.Code);
    }

    [Theory]
    [InlineData("https://other.example.org/?state=STATE&code=ok")]
    [InlineData("http://127.0.0.1:49174/callback/?state=wrong&code=ok")]
    [InlineData("http://127.0.0.1:49174/callback/?state=STATE&code=a&code=b")]
    public async Task InvalidResponseCannotReachTokenExchange(string location)
    {
        string? state = null;
        using var http = new HttpClient(new Handler(r =>
        {
            Assert.Equal(Origin + "connect/authorize", r.RequestUri!.GetLeftPart(UriPartial.Path));
            if (r.Method == HttpMethod.Get)
            {
                state = HttpUtility.ParseQueryString(r.RequestUri.Query)["state"];
                return Json("""{"version":1,"csrf":"proof"}""");
            }
            Assert.NotNull(state);
            return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(location.Replace("STATE", state)) } };
        }));
        var ex = await Assert.ThrowsAsync<ControlException>(() =>
            NativeLogin.AuthorizeAsync(http, new(Origin), "user", "dummy", "123456", default));
        Assert.Equal("InvalidAuthorizationResponse", ex.Code);
    }
}
