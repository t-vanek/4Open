using System.Buffers.Binary;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace FourOpen.Communication.GameHost;

/// <summary>Local topology binds one approved identity to the SHA-256 digest of its leaf
/// certificate. The caller owns the certificates and supplies the trust root independently.</summary>
public sealed record PeerCredentials(PeerIdentity Local, X509Certificate2 Certificate, X509Certificate2 Root,
    PeerIdentity ExpectedPeer, string ExpectedSha256)
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>One full-duplex Game Host v2 connection. Takes ownership of the supplied transport.
/// A failed or interrupted frame closes the connection because its next boundary is unknown.</summary>
public sealed class PeerChannel : IAsyncDisposable
{
    private static readonly SslApplicationProtocol Protocol = new("4open-game/2");
    private readonly SslStream _tls;
    private readonly PeerIdentity _local;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _read = new(1, 1);
    private readonly SemaphoreSlim _write = new(1, 1);
    public PeerIdentity AuthenticatedPeer { get; }

    private PeerChannel(SslStream tls, PeerCredentials credentials) =>
        (_tls, _local, AuthenticatedPeer, _timeout) =
            (tls, credentials.Local, credentials.ExpectedPeer, credentials.Timeout);

    public static Task<PeerChannel> AcceptAsync(Stream transport, PeerCredentials credentials,
        CancellationToken token = default) => OpenAsync(transport, null, credentials, token);

    public static Task<PeerChannel> ConnectAsync(Stream transport, string targetHost, PeerCredentials credentials,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetHost);
        return OpenAsync(transport, targetHost, credentials, token);
    }

    private static async Task<PeerChannel> OpenAsync(Stream transport, string? targetHost,
        PeerCredentials credentials, CancellationToken token)
    {
        var tls = new SslStream(transport, leaveInnerStreamOpen: false);
        try
        {
            if (!GameWire.Valid(credentials.Local) || !GameWire.Valid(credentials.ExpectedPeer) ||
                credentials.Local.Scope != credentials.ExpectedPeer.Scope || credentials.Local == credentials.ExpectedPeer ||
                !credentials.Certificate.HasPrivateKey || credentials.ExpectedSha256 is not { Length: 64 } pin ||
                !credentials.Root.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority) ||
                !pin.All(char.IsAsciiHexDigit) || pin.Equals(credentials.Certificate.GetCertHashString(HashAlgorithmName.SHA256),
                    StringComparison.OrdinalIgnoreCase) || credentials.Timeout.TotalMilliseconds is < 1 or > uint.MaxValue - 1)
                throw new AuthenticationException("Invalid peer credentials or identity binding.");

            var expected = Convert.FromHexString(pin);
            string usage = targetHost == null ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1";
            var chain = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                CustomTrustStore = { credentials.Root },
                ApplicationPolicy = { new Oid(usage) },
                DisableCertificateDownloads = true,
                RevocationMode = X509RevocationMode.NoCheck // offline lab CA with explicitly pinned leaves
            };
            bool Verify(object _, X509Certificate? remote, X509Chain? path, SslPolicyErrors errors) =>
                errors == SslPolicyErrors.None && path is { ChainElements.Count: >= 2 } && remote is X509Certificate2 leaf &&
                CryptographicOperations.FixedTimeEquals(expected, leaf.GetCertHash(HashAlgorithmName.SHA256)) &&
                !leaf.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority) &&
                leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>()
                    .Any(e => e.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == usage));

            using var limit = Limit(token, credentials.Timeout);
            if (targetHost == null)
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = credentials.Certificate,
                    ClientCertificateRequired = true,
                    CertificateChainPolicy = chain,
                    RemoteCertificateValidationCallback = Verify,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    AllowTlsResume = false, AllowRenegotiation = false, ApplicationProtocols = [Protocol]
                }, limit.Token);
            else
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = targetHost,
                    ClientCertificates = [credentials.Certificate],
                    CertificateChainPolicy = chain,
                    RemoteCertificateValidationCallback = Verify,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    AllowTlsResume = false, AllowRenegotiation = false, ApplicationProtocols = [Protocol]
                }, limit.Token);
            if (!tls.IsMutuallyAuthenticated || !tls.IsEncrypted || tls.NegotiatedApplicationProtocol != Protocol)
                throw new AuthenticationException("Mutual TLS and Game Host v2 are required.");
            return new PeerChannel(tls, credentials);
        }
        catch { await tls.DisposeAsync(); throw; }
    }

    private static CancellationTokenSource Limit(CancellationToken token, TimeSpan timeout)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        return limit;
    }

    public async Task<GameEnvelope> ReadAsync(CancellationToken token = default)
    {
        using var limit = Limit(token, _timeout);
        await _read.WaitAsync(limit.Token);
        try
        {
            var header = new byte[sizeof(int)];
            await _tls.ReadExactlyAsync(header, limit.Token);
            int length = BinaryPrimitives.ReadInt32BigEndian(header);
            if (length is <= 0 or > GameWire.MaxFrameBytes)
                throw new InvalidDataException("Invalid Game Host frame length.");
            var payload = new byte[length];
            await _tls.ReadExactlyAsync(payload, limit.Token);
            var frame = GameWire.Decode(payload);
            GameWire.Validate(frame, AuthenticatedPeer, _local, DateTimeOffset.UtcNow);
            return frame;
        }
        catch { await DisposeAsync(); throw; }
        finally { _read.Release(); }
    }

    public async Task WriteAsync(GameEnvelope frame, CancellationToken token = default)
    {
        var now = DateTimeOffset.UtcNow;
        GameWire.Validate(frame, _local, AuthenticatedPeer, now);
        var remaining = frame.Deadline - now;
        using var limit = Limit(token, remaining < _timeout ? remaining : _timeout);
        await _write.WaitAsync(limit.Token);
        try
        {
            byte[] payload = GameWire.Encode(frame);
            var header = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
            GameWire.Validate(frame, _local, AuthenticatedPeer, DateTimeOffset.UtcNow);
            try
            {
                await _tls.WriteAsync(header, limit.Token);
                await _tls.WriteAsync(payload, limit.Token);
            }
            catch { await DisposeAsync(); throw; }
        }
        finally { _write.Release(); }
    }

    public ValueTask DisposeAsync() => _tls.DisposeAsync();
}
