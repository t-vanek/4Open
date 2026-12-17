using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TMap.Data;
using TMap.Server;
using TMap.Server.Security;

namespace MapVisibility;

// Only the synthetic accounts created by the four test clients may enter this isolated map.
sealed class TestEntries : IMapEntryStore
{
    private readonly ConcurrentDictionary<uint, MapEntry> _logins = new();
    public int Validated { get; private set; }
    public int Entered { get; private set; }

    public void Add(uint id, uint key) => _logins[id] = new MapEntry(200 + id, id, key, 7, 1, "127.0.0.1", 5816);

    public Task<bool> ValidateAsync(MapEntry entry)
    {
        Validated++;
        return Task.FromResult(_logins.GetValueOrDefault(entry.CharId) == entry);
    }

    public Task<bool> EnterAsync(MapEntry entry)
    {
        Entered++;
        return Task.FromResult(_logins.GetValueOrDefault(entry.CharId) == entry);
    }
}

// One pair of short-lived certificates for both starts of the World process.
// Its content root is the empty scratch directory so no deployment settings are loaded.
sealed class WorldFixture
{
    private readonly string _mapPin = Certificate("map", "1.3.6.1.5.5.7.3.2");
    public MapServerOptions Options { get; } = new()
    {
        GroupId = 7, ServerId = 1, WorldPort = 3815, Channels = [1, 2], Port = 5816,
        WorldTls = new PeerTlsClientOptions
        {
            CertificatePath = "/tmp/map.pfx", ServerName = "world.test",
            ServerSha256 = Certificate("world", "1.3.6.1.5.5.7.3.1")
        }
    };

    private static string Certificate(string role, string usage)
    {
        using var key = RSA.Create(2048);
        var name = role + ".test";
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(usage) }, false));
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-1), now.AddMinutes(10));
        File.WriteAllBytes($"/tmp/{role}.pfx", certificate.Export(X509ContentType.Pfx));
        return certificate.GetCertHashString(HashAlgorithmName.SHA256);
    }

    public Process Start()
    {
        var config = new ProcessStartInfo("dotnet", "/world/TWorld.Server.dll")
        {
            WorkingDirectory = "/tmp", UseShellExecute = false,
            Environment =
            {
                ["World__GroupId"] = Options.GroupId.ToString(),
                ["World__Port"] = Options.WorldPort.ToString(),
                ["World__PeerTls__CertificatePath"] = "/tmp/world.pfx",
                ["World__PeerTls__Peers__0__Sha256"] = _mapPin,
                ["World__PeerTls__Peers__0__Role"] = "Map",
                ["World__PeerTls__Peers__0__ServerId"] = "1025"
            }
        };
        return Process.Start(config) ?? throw new InvalidOperationException("World did not start.");
    }
}
