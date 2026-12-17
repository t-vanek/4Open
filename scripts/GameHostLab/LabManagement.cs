using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using FourOpen.Communication;
using FourOpen.Orchestrator.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FourOpen.Game.Lab;

internal static class LabManagement
{
    internal static async Task<(WebApplication App, Guid Actor)> PrepareAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux lab only.");
        token.ThrowIfCancellationRequested();
        // Keep the database, data protection keys and unused v1 ledger on the private tmpfs.
        var root = Directory.CreateTempSubdirectory("control-");
        var v1 = root.CreateSubdirectory("v1").FullName;
        SignEmptyCatalog(v1);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development, ContentRootPath = root.FullName,
            ApplicationName = typeof(ControlHost).Assembly.GetName().Name
        });
        builder.Logging.ClearProviders();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:LocalState"] = $"Data Source={root.FullName}/control.db;Pooling=False",
            ["Identity:KeyDirectory"] = root.CreateSubdirectory("keys").FullName,
            ["Identity:RequireMfa"] = "true",
            ["Control:DockerControl"] = "false",
            ["Agents:Enabled"] = "false",
            ["Infrastructure:Enabled"] = "true",
            ["Infrastructure:Address"] = "127.0.0.1",
            ["Infrastructure:Port"] = "9443",
            ["Infrastructure:ServerPfx"] = "/keys/leaf.pfx",
            ["Infrastructure:ClientCa"] = "/keys/root.cer",
            ["Infrastructure:Catalog"] = v1,
            ["Infrastructure:Directory"] = v1,
            // Fleet requires a pin. No agent certificate is issued with this digest.
            ["Infrastructure:Nodes:unused"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            ["Permissions:1"] = "services.read,agents.read,agents.control,services.start,services.stop,audit.read"
        });
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 9444, l => l.UseHttps("/keys/leaf.pfx")));

        var app = ControlHost.Build(builder);
        try
        {
            await ControlHost.Prepare(app.Services, initialize: true);
            var accounts = app.Services.GetRequiredService<Accounts>();
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var actor = await accounts.Provision("lab-admin", 1, password, token);
            var enrollment = new Uri(await accounts.Enroll("lab-admin", token));
            var secret = QueryHelpers.ParseQuery(enrollment.Query)["secret"].ToString();
            if (secret.Length == 0 || !secret.All(c => c is >= 'A' and <= 'Z' or >= '2' and <= '7'))
                throw new InvalidDataException("Invalid lab MFA enrollment.");
            await ControlHost.Prepare(app.Services, initialize: false);

            // Publish only the three fields needed by the local client. Set mode at
            // creation so even a short-lived file is never readable by other users.
            var temporary = $"/state/.operator-{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var file = new FileStream(temporary, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                    Options = FileOptions.Asynchronous,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                }))
                    await JsonSerializer.SerializeAsync(file, new { actor, password, secret }, cancellationToken: token);
                File.Move(temporary, "/state/operator.json", overwrite: true);
            }
            finally { File.Delete(temporary); }
            return (app, actor);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    internal static async Task CheckAuditAsync(WebApplication app, Guid actor, Guid plan, CancellationToken token)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDb>();
        var audit = await db.Audit.Where(e => e.OperatorId == actor && e.OperationId == plan)
            .Select(e => new { e.RequestId, e.Action, e.Outcome }).ToArrayAsync(token);
        var confirmations = audit.Where(e => e.Action == "GameHost.Confirm").ToArray();
        if (audit.Count(e => e.Action == "GameHost.Preview" && e.Outcome == "Prepared") != 1 ||
            confirmations.Length != 2 || confirmations[0].RequestId == null ||
            confirmations[0].RequestId != confirmations[1].RequestId ||
            !confirmations.Any(e => e.Outcome == "Requested") ||
            !confirmations.Any(e => e.Outcome == (Program.LostReply ? "Pending" : "Succeeded")) ||
            !Program.Manual && !audit.Any(e => e.Action == "GameHost.Verify" &&
                e.Outcome == (Program.LostReply ? "Closed" : "Succeeded")))
            throw new InvalidDataException("Missing console audit trail.");
    }

    private static void SignEmptyCatalog(string directory)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var data = JsonSerializer.SerializeToUtf8Bytes(new Catalog("lab", "unused", "unused", []));
        File.WriteAllBytes(Path.Combine(directory, "catalog.json"), data);
        File.WriteAllText(Path.Combine(directory, "publisher.pem"), key.ExportSubjectPublicKeyInfoPem());
        File.WriteAllBytes(Path.Combine(directory, "catalog.sig"),
            key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
    }
}
