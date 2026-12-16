using FourOpen.Orchestrator.Contracts.V2;
using DnsClient;
using DnsClient.Protocol;
using System.Net;
using System.Text.Json;

namespace FourOpen.Admin.Client.Discovery;

public sealed class ControlServerResolver : IControlServerResolver
{
    private sealed record Profile(string Name, Uri[] Issuers, string? Domain, IReadOnlyList<AgentChoice> Instances);
    internal sealed record Target(string Host, int Port, int Priority, int Weight);
    private readonly Dictionary<string, Profile> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, CancellationToken, Task<Target[]>> _lookup;
    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { MaxResponseContentBufferSize = 65536 };

    public IReadOnlyList<string> Profiles { get; }
    public string? DefaultProfile { get; }

    public ControlServerResolver(DiscoveryOptions options) : this(options, Client, Lookup, TimeSpan.FromSeconds(3)) { }

    internal ControlServerResolver(DiscoveryOptions options, HttpClient http,
        Func<string, CancellationToken, Task<Target[]>> lookup, TimeSpan timeout)
    {
        _http = http;
        _lookup = lookup;
        _timeout = timeout;
        if (options.Profiles is not { Length: > 0 and <= 64 }) throw InvalidConfig();
        foreach (var p in options.Profiles)
        {
            if (p == null || string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 60 || p.Name.Trim() != p.Name ||
                p.Name.Any(char.IsControl) || p.Issuers is not { Length: > 0 and <= 16 }) throw InvalidConfig();
            if (p.SrvDomain is { } zone
                ? Uri.CheckHostName(zone) != UriHostNameType.Dns || !zone.Contains('.') || zone.EndsWith('.')
                : p.Issuers.Length != 1) throw InvalidConfig();
            var issuers = p.Issuers.Select(ParseIssuer).ToArray();
            var nodes = p.Instances;
            if (nodes == null || nodes.Length > 255 || nodes.Any(n => n?.Target == null ||
                    n.Target.NodeId == Guid.Empty || n.Target.ServiceId is < 1281 or > 1535 ||
                    !ValidLabel(n.Name) || !ValidLabel(n.Target.EnvironmentId)) ||
                nodes.Select(n => n.Target.EnvironmentId).Distinct().Count() > 1 ||
                nodes.Select(n => n.Target.NodeId).Distinct().Count() != nodes.Length ||
                nodes.Select(n => n.Target.ServiceId).Distinct().Count() != nodes.Length ||
                nodes.Select(n => n.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != nodes.Length)
                throw InvalidConfig();
            if (!_profiles.TryAdd(p.Name, new(p.Name, issuers, p.SrvDomain, Array.AsReadOnly(nodes.ToArray()))))
                throw InvalidConfig();
        }
        Profiles = Array.AsReadOnly(_profiles.Keys.ToArray());
        if (options.DefaultProfile != null && !_profiles.ContainsKey(options.DefaultProfile)) throw InvalidConfig();
        DefaultProfile = options.DefaultProfile ?? (Profiles.Count == 1 ? Profiles[0] : null);
    }

    private static bool ValidLabel(string? label) => label is { Length: > 0 and <= 64 } &&
        label.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static DiscoveryException InvalidConfig() => new(DiscoveryError.Configuration);

    private static Uri ParseIssuer(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo != "" || uri.Port == 0 || !uri.IsWellFormedOriginalString() ||
            (value != uri.AbsoluteUri && value != uri.GetLeftPart(UriPartial.Authority)) ||
            uri.AbsolutePath != "/" || uri.Query != "" || uri.Fragment != "") throw InvalidConfig();
        return uri;
    }

    private static async Task<Target[]> Lookup(string query, CancellationToken ct)
    {
        var servers = NameServer.ResolveNameServers(true, false).ToArray();
        if (servers.Length == 0) throw new DiscoveryException(DiscoveryError.Dns);
        var dns = new LookupClient(new LookupClientOptions(servers) { AutoResolveNameServers = false, Retries = 0 });
        var reply = await dns.QueryAsync(query, QueryType.SRV, QueryClass.IN, ct);
        if (reply.HasError) throw new DiscoveryException(DiscoveryError.Dns);
        return reply.Answers.OfType<SrvRecord>().Select(s =>
            new Target(s.Target.Value.TrimEnd('.'), s.Port, s.Priority, s.Weight)).ToArray();
    }

    private async Task<Uri> Resolve(Profile profile, CancellationToken ct)
    {
        if (profile.Domain == null) return profile.Issuers.Single();
        var answers = await _lookup($"_4openadmin._tcp.{profile.Domain}.", ct);
        if (answers.Length == 0 || answers.Any(a => a.Host.Length == 0)) throw new DiscoveryException(DiscoveryError.NoService);
        // DNS can choose only a configured identity. Never build an authorization URL from a DNS response.
        var candidates = (from target in answers
                          from issuer in profile.Issuers
                          where target.Host.Equals(issuer.IdnHost, StringComparison.OrdinalIgnoreCase) && target.Port == issuer.Port
                          select (target, issuer)).ToArray();
        if (candidates.Length == 0) throw new DiscoveryException(DiscoveryError.UntrustedTarget);
        var tier = candidates.GroupBy(c => c.target.Priority).MinBy(g => g.Key)!.ToArray();
        int total = tier.Sum(t => t.target.Weight);
        if (total == 0) return tier[Random.Shared.Next(tier.Length)].issuer;
        int n = Random.Shared.Next(total);
        foreach (var (target, issuer) in tier)
            if ((n -= target.Weight) < 0) return issuer;
        throw new DiscoveryException(DiscoveryError.NoService);
    }

    public async Task<DiscoveryResult> DiscoverAsync(string? profile = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        profile ??= DefaultProfile;
        if (profile == null) return new(Profiles, null);
        if (!_profiles.TryGetValue(profile, out var selected)) throw new DiscoveryException(DiscoveryError.ProfileNotFound);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timeout);
        try
        {
            var issuer = await Resolve(selected, limit.Token);
            await ServerIdentityValidator.VerifyAsync(_http, issuer, limit.Token);
            limit.Token.ThrowIfCancellationRequested();
            return new(Profiles, new(selected.Name, issuer) { Instances = selected.Instances });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new DiscoveryException(DiscoveryError.Timeout); }
        catch (DnsResponseException) { throw new DiscoveryException(DiscoveryError.Dns); }
        catch (HttpRequestException ex)
        {
            throw new DiscoveryException(ex.HttpRequestError switch
            {
                HttpRequestError.SecureConnectionError => DiscoveryError.Tls,
                HttpRequestError.NameResolutionError => DiscoveryError.Dns,
                HttpRequestError.ConfigurationLimitExceeded => DiscoveryError.InvalidMetadata,
                _ => DiscoveryError.Unavailable
            });
        }
        catch (JsonException) { throw new DiscoveryException(DiscoveryError.InvalidMetadata); }
    }
}

internal static class ServerIdentityValidator
{
    internal static async Task VerifyAsync(HttpClient client, Uri issuer, CancellationToken token)
    {
        var metadata = BrowserLogin.Endpoint(issuer, "/.well-known/openid-configuration");
        using var response = await client.GetAsync(metadata, token);
        if ((int)response.StatusCode is >= 300 and < 400) throw new DiscoveryException(DiscoveryError.InvalidMetadata);
        if (response.StatusCode != HttpStatusCode.OK) throw new DiscoveryException(DiscoveryError.Unavailable);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new DiscoveryException(DiscoveryError.InvalidMetadata);
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token),
            new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
        var root = document.RootElement;
        bool Match(string field, Uri uri) => root.TryGetProperty(field, out var value) &&
            value.ValueKind == JsonValueKind.String && value.GetString() == uri.AbsoluteUri;
        bool Supports(string field, string required) => root.TryGetProperty(field, out var values) &&
            values.ValueKind == JsonValueKind.Array && values.EnumerateArray().Any(v =>
                v.ValueKind == JsonValueKind.String && v.GetString() == required);
        if (root.ValueKind != JsonValueKind.Object || !Match("issuer", issuer) ||
            !Match("authorization_endpoint", BrowserLogin.Endpoint(issuer, "/connect/authorize")) ||
            !Match("token_endpoint", BrowserLogin.Endpoint(issuer, "/connect/token")) ||
            !Supports("code_challenge_methods_supported", "S256") ||
            !Supports("scopes_supported", "control") || !Supports("scopes_supported", "offline_access") ||
            !Supports("scopes_supported", "openid"))
            throw new DiscoveryException(DiscoveryError.InvalidMetadata);
    }
}
