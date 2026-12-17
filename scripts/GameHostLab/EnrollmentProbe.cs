using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FourOpen.Communication;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace FourOpen.Game.Lab;

// One real deployment session across a CLI revocation in check_enrollment.py.
internal static class EnrollmentProbe
{
    internal static async Task RunAsync(ushort port)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = limit.Token;
        using var agent = X509CertificateLoader.LoadPkcs12FromFile("worker/runtime/agent/agent.pfx",
            null, X509KeyStorageFlags.EphemeralKeySet);
        using var ca = X509CertificateLoader.LoadCertificateFromFile("worker/runtime/agent/ca.pem");
        await using var hub = new HubConnectionBuilder().WithUrl($"https://127.0.0.1:{port}/agents/v2", options =>
        {
            options.SkipNegotiation = true;
            options.Transports = HttpTransportType.WebSockets;
            options.ClientCertificates = new X509CertificateCollection { agent };
            options.WebSocketConfiguration = socket =>
            {
                socket.Proxy = null;
                // Connect to loopback directly. Validate the actual DNS SAN and the
                // issuing CA from this enrollment independently of system trust.
                socket.RemoteCertificateValidationCallback = (_, peer, _, _) =>
                {
                    if (peer is not X509Certificate2 leaf ||
                        !leaf.MatchesHostname("enrollment.example.test", allowWildcards: false, allowCommonName: false))
                        return false;
                    using var chain = new X509Chain();
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.CustomTrustStore.Add(ca);
                    chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
                    chain.ChainPolicy.DisableCertificateDownloads = true;
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    return chain.Build(leaf);
                };
            };
        }).Build();
        await hub.StartAsync(token);
        var hello = new Handshake(2, "node-b", "lab", "europe", Guid.NewGuid(), Guid.NewGuid());
        var session = await hub.InvokeAsync<Session>(nameof(IDeploymentHub.Open), hello, token);
        Task<Work?> Report(long sequence) => hub.InvokeAsync<Work?>(nameof(IDeploymentHub.Report),
            new Inventory(hello.Node, hello.Boot, session.Id, sequence, hello.Journal, []), token);
        if (await Report(1) != null) throw new InvalidOperationException("Unexpected lab work.");
        Console.WriteLine("ready");
        if (await Console.In.ReadLineAsync(token) != "revoked")
            throw new InvalidOperationException("Expected a revocation checkpoint.");
        try { await Report(2); }
        catch (HubException error) when (error.Message.EndsWith("AgentDenied", StringComparison.Ordinal))
        {
            Console.WriteLine("denied");
            return;
        }
        throw new InvalidOperationException("Revoked Agent still reported on the original connection.");
    }
}
