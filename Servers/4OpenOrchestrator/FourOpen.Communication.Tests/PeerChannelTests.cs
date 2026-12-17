using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using FourOpen.Communication.GameHost;
using static FourOpen.Communication.Tests.GamePeerCertificates;

namespace FourOpen.Communication.Tests;

public sealed class PeerChannelTests : IAsyncLifetime
{
    private const string ServerName = "population.test";
    private static readonly GameScope Scope = new("lab", "europe");
    private static readonly PeerIdentity Sender = new(Scope, PeerRole.GameHost, "host-a");
    private static readonly PeerIdentity Receiver = new(Scope, PeerRole.Population, "population");
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(15));
    private readonly TcpClient _outgoing = new(AddressFamily.InterNetwork);
    private TcpClient _incoming = null!;
    private readonly PeerCredentials _client, _server;

    public PeerChannelTests()
    {
        using var issuer = RootCertificate();
        var root = X509CertificateLoader.LoadCertificate(issuer.RawData);
        var client = Issue(issuer, "host-a.test", false);
        var server = Issue(issuer, ServerName, true);
        _client = new(Sender, client, root, Receiver, server.GetCertHashString(HashAlgorithmName.SHA256));
        _server = new(Receiver, server, root, Sender, client.GetCertHashString(HashAlgorithmName.SHA256));
    }

    public async Task InitializeAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var pending = listener.AcceptTcpClientAsync(_stop.Token);
        await _outgoing.ConnectAsync((IPEndPoint)listener.LocalEndpoint, _stop.Token);
        _incoming = await pending;
    }

    public Task DisposeAsync()
    {
        _incoming?.Dispose();
        _outgoing.Dispose();
        _client.Certificate.Dispose();
        _server.Certificate.Dispose();
        _client.Root.Dispose();
        _stop.Dispose();
        return Task.CompletedTask;
    }

    private Task<PeerChannel> Accept(PeerCredentials? credentials = null) =>
        PeerChannel.AcceptAsync(_incoming.GetStream(), credentials ?? _server, _stop.Token);

    private static GameEnvelope Sample() => new(2, "population.region-sample", 1, Sender, Receiver,
        Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(15), 1,
        JsonSerializer.SerializeToElement(new { Count = 3 }), Sequence: 1, Step: 1, Generation: 1);

    [Fact]
    public async Task OnlyLocallyBoundIdentitiesCanSendAndReadACompleteFrame()
    {
        var listening = Accept();
        await using var client = await PeerChannel.ConnectAsync(_outgoing.GetStream(), ServerName, _client, _stop.Token);
        await using var server = await listening;
        Assert.Equal(Sender, server.AuthenticatedPeer);
        Assert.Equal(Receiver, client.AuthenticatedPeer);
        var frame = Sample();
        await Assert.ThrowsAsync<InvalidDataException>(() => client.WriteAsync(frame with { Source = Sender with { Id = "host-b" } }));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.WriteAsync(frame with { Deadline = DateTimeOffset.UtcNow }));
        await client.WriteAsync(frame, _stop.Token);
        Assert.Equal(GameWire.Encode(frame), GameWire.Encode(await server.ReadAsync(_stop.Token)));
    }

    private static Task<Exception?> Finish<T>(Task<T> handshake) where T : IAsyncDisposable =>
        Record.ExceptionAsync(async () => { await using var connection = await handshake; });

    [Theory]
    [InlineData("self-trusted-leaf")]
    [InlineData("wrong-client-pin")]
    [InlineData("wrong-server-pin")]
    [InlineData("wrong-client-root")]
    [InlineData("wrong-server-root")]
    [InlineData("wrong-name")]
    public async Task ACorrectPinCannotReplaceChainOrNameValidationAndConversely(string fault)
    {
        using var otherRoot = RootCertificate();
        using var selfSigned = Issue(null, "host-a.test", false);
        var server = _server;
        var client = _client;
        string host = ServerName;
        switch (fault)
        {
            case "self-trusted-leaf":
                server = server with { Root = selfSigned, ExpectedSha256 = selfSigned.GetCertHashString(HashAlgorithmName.SHA256) };
                client = client with { Certificate = selfSigned };
                break;
            case "wrong-client-pin": server = server with { ExpectedSha256 = new string('0', 64) }; break;
            case "wrong-server-pin": client = client with { ExpectedSha256 = new string('0', 64) }; break;
            case "wrong-client-root": server = server with { Root = otherRoot }; break;
            case "wrong-server-root": client = client with { Root = otherRoot }; break;
            case "wrong-name": host = "another.test"; break;
        }
        var result = await Task.WhenAll(Finish(Accept(server)),
            Finish(PeerChannel.ConnectAsync(_outgoing.GetStream(), host, client, _stop.Token)));
        // TLS 1.3 may finish client authentication locally before the server rejects the client.
        Assert.IsAssignableFrom<AuthenticationException>(result[server != _server ? 0 : 1]);
    }

    // Raw TLS lets the negative tests submit a malformed prefix or a forged source. The
    // receiver still runs the actual channel and the test client verifies the server CA.
    private async Task<SslStream> RawClient(string? protocol = "4open-game/2", bool identify = true)
    {
        var tls = new SslStream(_outgoing.GetStream());
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = ServerName,
                ClientCertificates = identify ? [_client.Certificate] : null,
                ApplicationProtocols = protocol == null ? null : [new(protocol)],
                CertificateChainPolicy = new X509ChainPolicy
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { _client.Root },
                    RevocationMode = X509RevocationMode.NoCheck, DisableCertificateDownloads = true
                }
            }, _stop.Token);
            return tls;
        }
        catch { await tls.DisposeAsync(); throw; }
    }

    [Theory]
    [InlineData("4open-game/1", true)]
    [InlineData(null, true)]
    [InlineData("4open-game/2", false)]
    public async Task RejectsOldOrMissingProtocolAndUnauthenticatedClients(string? protocol, bool identify)
    {
        var result = await Task.WhenAll(Finish(Accept()), Finish(RawClient(protocol, identify)));
        Assert.True(result[0] is AuthenticationException or IOException, result[0]?.ToString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(GameWire.MaxFrameBytes + 1)]
    [InlineData(int.MaxValue)]
    public async Task InvalidLengthFailsBeforeAnyBodyIsRead(int length)
    {
        var listening = Accept();
        await using var client = await RawClient();
        await using var server = await listening;
        byte[] prefix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, length);
        await client.WriteAsync(prefix, _stop.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => server.ReadAsync(_stop.Token));
    }

    [Theory]
    [InlineData("sender")]
    [InlineData("version")]
    [InlineData("expired")]
    [InlineData("valid")]
    public async Task FragmentedInputChecksTheSourceVersionAndDeadlineAtReceipt(string example)
    {
        var listening = Accept();
        await using var client = await RawClient();
        await using var server = await listening;
        var data = JsonNode.Parse(GameWire.Encode(Sample()))!;
        switch (example)
        {
            case "sender": data["Source"]!["Id"] = "host-b"; break;
            case "version": data["Version"] = 1; break;
            case "expired": data["Deadline"] = DateTimeOffset.UtcNow.AddMinutes(-1); break;
        }
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(data);
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, payload.Length);
        await client.WriteAsync(prefix.AsMemory(0, 1), _stop.Token);
        await client.WriteAsync(prefix.AsMemory(1), _stop.Token);
        await client.WriteAsync(payload.AsMemory(0, 7), _stop.Token);
        await client.WriteAsync(payload.AsMemory(7), _stop.Token);
        if (example == "valid")
            Assert.Equal(3, (await server.ReadAsync(_stop.Token)).Payload.GetProperty("Count").GetInt32());
        else await Assert.ThrowsAsync<InvalidDataException>(() => server.ReadAsync(_stop.Token));
    }

    [Fact]
    public async Task AStalledHandshakeUsesItsOwnDeadline()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Accept(_server with { Timeout = TimeSpan.FromMilliseconds(150) }).WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.False(_stop.IsCancellationRequested);
    }

    [Fact]
    public async Task CancellingAPartialFrameClosesTheStream()
    {
        var listening = Accept();
        await using var client = await RawClient();
        await using var server = await listening;
        await client.WriteAsync(new byte[] { 0, 0 }, _stop.Token);
        using var cancel = new CancellationTokenSource();
        var reading = server.ReadAsync(cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => server.ReadAsync(_stop.Token));
    }
}
