using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FourOpen.Communication;
using FourOpen.Communication.GameHost;

namespace FourOpen.Game.Lab;

internal sealed record LabBoot(string NodeId, Guid BootId);

internal static class LabPeers
{
    internal static readonly GameScope Scope = new("lab", "europe");
    internal static readonly PeerIdentity Control = new(Scope, PeerRole.Orchestrator, "control");
    internal static readonly PeerIdentity Population = new(Scope, PeerRole.Population, "population");
    internal static readonly Guid WorldId = new("5e5bbf72-7640-4281-a7bf-e737957d724d");
    internal const long Revision = 7;
    internal static PeerIdentity Host(string node) => new(Scope, PeerRole.GameHost, $"host-{node}");
    internal static PeerIdentity Agent(string node) => new(Scope, PeerRole.Agent, $"agent-{node}");
    internal static Guid Operator => Guid.Parse(File.ReadAllText("/keys/operator"));
    private static readonly string Manifest = Path.Combine(AppContext.BaseDirectory, "Europe.v2.example.yaml");
    internal static string Yaml => File.ReadAllText(Manifest);
    internal static string Digest(string node)
    {
        string service = node == "c" ? Population.Id : $"game-host-{node}";
        return Names.Hash($"{service}-{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Manifest)))}");
    }

    // The control process receives no leaf pins for a game service. The hosts
    // have a separate direct data path to Population, with no route via control.
    private static bool Neighbors(PeerIdentity peer, PeerIdentity other) => (peer.Role, other.Role) switch
    {
        (PeerRole.Agent, PeerRole.Orchestrator) or (PeerRole.Orchestrator, PeerRole.Agent) or
        (PeerRole.GameHost, PeerRole.Population) or (PeerRole.Population, PeerRole.GameHost) => true,
        (PeerRole.GameHost, PeerRole.Agent) or (PeerRole.Agent, PeerRole.GameHost) => peer.Id[^1] == other.Id[^1],
        (PeerRole.Agent, PeerRole.Population) => peer == Agent("c"),
        (PeerRole.Population, PeerRole.Agent) => other == Agent("c"),
        _ => false
    };

    // The runner starts an isolated issuer. Each process receives a private
    // read-only directory with its own leaf. No CA key or reusable credentials are written.
    internal static void Issue(string directory)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ca = new CertificateRequest("CN=4Open disposable lab", key, HashAlgorithmName.SHA256);
        ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        ca.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        using var root = ca.CreateSelfSigned(now.AddMinutes(-1), now.AddMinutes(30));
        var actor = Guid.NewGuid().ToString();
        PeerIdentity[] peers = [Control, Agent("a"), Host("a"), Agent("b"), Host("b"), Agent("c"), Population];
        foreach (var peer in peers)
        {
            string path = Path.Combine(directory, peer.Id);
            Directory.CreateDirectory(path);
            using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest($"CN={peer.Id}.test", leafKey, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            var purpose = new OidCollection();
            if (peer.Role != PeerRole.Agent) purpose.Add(new Oid("1.3.6.1.5.5.7.3.1"));
            if (peer.Role is PeerRole.Agent or PeerRole.GameHost) purpose.Add(new Oid("1.3.6.1.5.5.7.3.2"));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(purpose, true));
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(peer.Id + ".test");
            if (peer == Control)
            {
                names.AddIpAddress(System.Net.IPAddress.Loopback);
                File.WriteAllText(Path.Combine(path, "root.pem"), root.ExportCertificatePem());
            }
            request.CertificateExtensions.Add(names.Build());
            using var cert = request.Create(root, now.AddMinutes(-1), now.AddMinutes(20), RandomNumberGenerator.GetBytes(16));
            using var leaf = cert.CopyWithPrivateKey(leafKey);
            using var file = new FileStream(Path.Combine(path, "leaf.pfx"), FileMode.CreateNew);
            file.Write(leaf.Export(X509ContentType.Pfx));
            File.WriteAllBytes(Path.Combine(path, "root.cer"), root.RawData);
            if (peer == Control || peer == Agent("a") || peer == Agent("b"))
                File.WriteAllText(Path.Combine(path, "operator"), actor);
            foreach (var other in peers.Where(p => Neighbors(peer, p)))
            {
                string destination = Path.Combine(directory, other.Id);
                Directory.CreateDirectory(destination);
                File.WriteAllText(Path.Combine(destination, peer.Id + ".sha256"), cert.GetCertHashString(HashAlgorithmName.SHA256));
            }
        }
    }

    private static readonly Lazy<X509Certificate2> Root = new(() =>
        X509CertificateLoader.LoadCertificateFromFile("/keys/root.cer"));
    private static readonly Lazy<X509Certificate2> Leaf = new(() =>
        X509CertificateLoader.LoadPkcs12FromFile("/keys/leaf.pfx", null, X509KeyStorageFlags.EphemeralKeySet));

    internal static PeerCredentials Credentials(PeerIdentity local, PeerIdentity peer) => new(local, Leaf.Value,
        Root.Value, peer, File.ReadAllText($"/keys/{peer.Id}.sha256"));

    internal static async Task<PeerChannel> ConnectAsync(string path, PeerIdentity local, PeerIdentity peer,
        CancellationToken token)
    {
        for (int attempt = 0; ; ++attempt)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token);
                return await PeerChannel.ConnectAsync(new NetworkStream(socket, true), peer.Id + ".test",
                    Credentials(local, peer) with
                    {
                        Timeout = Program.WithConsole && peer == Control ? Program.Duration : TimeSpan.FromSeconds(10)
                    }, token);
            }
            catch (SocketException) when (attempt < 30 && !socket.Connected)
            {
                socket.Dispose();
                await Task.Delay(100, token);
            }
            catch { socket.Dispose(); throw; }
        }
    }
}
