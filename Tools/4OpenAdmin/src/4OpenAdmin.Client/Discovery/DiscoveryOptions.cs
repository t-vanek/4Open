using FourOpen.Orchestrator.Contracts.V2;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FourOpen.Admin.Client.Discovery;

public sealed record ServerProfile(string Name, string[] Issuers, string? SrvDomain = null)
{
    public AgentChoice[] Instances { get; init; } = [];
}
public sealed record DiscoveryOptions(ServerProfile[] Profiles, string? DefaultProfile = null)
{
    public const string FileName = "4openadmin.profiles.json";

    // Profiles are installation policy. Never use the current working directory for implicit trust.
    public static DiscoveryOptions Load() => Load(Environment.GetEnvironmentVariable("FOUROPENADMIN_PROFILES"));

    internal static DiscoveryOptions Load(string? file)
    {
        var managed = !string.IsNullOrEmpty(file);
        if (!managed) file = Path.Combine(AppContext.BaseDirectory, FileName);
        if (!Path.IsPathFullyQualified(file!)) throw new DiscoveryException(DiscoveryError.Configuration);
        try
        {
            using var stream = File.OpenRead(file!);
            if (stream.Length > 65536) throw new DiscoveryException(DiscoveryError.Configuration);
            return JsonSerializer.Deserialize<DiscoveryOptions>(stream, new JsonSerializerOptions
            {
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                AllowDuplicateProperties = false
            }) ?? throw new DiscoveryException(DiscoveryError.Configuration);
        }
        catch (FileNotFoundException) when (!managed)
        {
            return new([new("Místní Orchestrator", ["https://localhost:7443/"])]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new DiscoveryException(DiscoveryError.Configuration);
        }
    }
}

public enum DiscoveryError { Configuration, ProfileNotFound, NoService, UntrustedTarget, Timeout, Dns, Tls, Unavailable, InvalidMetadata }

public sealed class DiscoveryException(DiscoveryError reason) : Exception(reason.ToString())
{
    public DiscoveryError Reason { get; } = reason;
}

public sealed record DiscoveredServer(string Name, Uri Issuer)
{
    public IReadOnlyList<AgentChoice> Instances { get; init; } = [];
}
public sealed record DiscoveryResult(IReadOnlyList<string> Profiles, DiscoveredServer? Server);

public interface IControlServerResolver
{
    IReadOnlyList<string> Profiles { get; }
    string? DefaultProfile { get; }
    Task<DiscoveryResult> DiscoverAsync(string? profile = null, CancellationToken cancellationToken = default);
}
