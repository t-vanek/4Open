using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FourOpen.Communication;

// The registry assigns placement. The signed, local catalog bounds what any peer may request.
public sealed record Package(string Image, string Type, string[] Nodes, int ClientPort = 0, int PublishedPort = 0,
    string? ConfigVolume = null, string? Network = null, string? DataVolume = null, bool CreateNetwork = false, bool CreateDataVolume = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DataSchema = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? RollbackTo = null);

public sealed record Catalog(string Environment, string Instance, string ConnectionRef,
    Dictionary<string, Dictionary<string, Package>> Sets)
{
    public static Catalog Load(string root)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, "catalog.json"));
        using var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(Path.Combine(root, "publisher.pem")));
        if (!key.VerifyData(bytes, File.ReadAllBytes(Path.Combine(root, "catalog.sig")),
            HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            throw new InvalidDataException("Invalid package signature");
        return JsonSerializer.Deserialize<Catalog>(bytes) ?? throw new InvalidDataException();
    }

    public Package Resolve(Target t)
    {
        if (Environment != t.Environment || Instance != t.Instance || !Names.Valid(t.Name) ||
            !Names.Valid(t.Node) || !Names.Valid(t.Environment) || !Names.Valid(t.Instance) ||
            !Names.Valid(t.PackageSet) || !Sets.TryGetValue(t.PackageSet, out var set) ||
            !set.TryGetValue(t.Name, out var p) || p.Type != t.Type || !p.Nodes.Contains(t.Node) ||
            !Regex.IsMatch(p.Image, @"\A[a-z0-9][a-z0-9.:/_-]{0,255}@sha256:[a-f0-9]{64}\z") ||
            p.ClientPort is < 0 or > 65535 || p.PublishedPort is < 0 or > 65535 ||
            (p.ClientPort == 0) != (p.PublishedPort == 0) ||
            new[] { p.Network, p.DataVolume, p.ConfigVolume }.Any(s => s != null && !Names.Valid(s)) ||
            p.Network is "host" or "bridge" or "none" || p.DataVolume != null && p.DataVolume == p.ConfigVolume ||
            (p.CreateNetwork && p.Network == null) || (p.CreateDataVolume && p.DataVolume == null) ||
            p.DataSchema != null && !Names.Valid(p.DataSchema) ||
            p.RollbackTo != null && (p.DataSchema == null || p.RollbackTo.Any(setName => !Names.Valid(setName))) ||
            t.Cpu is < 0 or > 128 || t.MemoryMiB is < 0 or > 1048576 ||
            t.Channels == null || t.Channels.Distinct().Count() != t.Channels.Length ||
            !t.ValidAddress || t.State is not ("Running" or "Stopped"))
            throw new InvalidDataException("Target outside approved catalog");
        return p;
    }

    // Both authority and controller must independently approve the exact running predecessor.
    public bool CanRestore(Target next, Target previous, Reading? actual)
    {
        if (actual is not { Managed: true, Running: true } || next.State != "Running" ||
            actual.Name != previous.Name || actual.Health is not (null or "healthy") ||
            previous.State != "Running" || next.ServiceId != previous.ServiceId ||
            (next.Node, next.Type, next.Group, next.Number) != (previous.Node, previous.Type, previous.Group, previous.Number))
            return false;
        var source = Resolve(previous);
        var destination = Resolve(next);
        return source.DataSchema != null && source.DataSchema == destination.DataSchema &&
            source.DataVolume == destination.DataVolume && source.Image == actual.Image &&
            destination.RollbackTo?.Contains(previous.PackageSet) == true &&
            previous.Digest(source) == actual.Digest;
    }
}

public static class Names
{
    public static bool Valid(string? s) => s != null && Regex.IsMatch(s, @"\A[a-z][a-z0-9-]{0,39}\z");
    public static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}

public sealed record Target(string Environment, string Instance, string Name, string Node, string Type,
    byte Group, byte Number, string PackageSet, string State, byte[] Channels, int Cpu, int MemoryMiB)
{
    public bool ValidAddress => Number != 0 && (Type switch
    {
        "World" => Group > 0 && Channels.Length == 0,
        "Map" => Group > 0,
        "Patch" or "Login" or "Log" => Group == 0 && Channels.Length == 0,
        _ => false
    });

    public string ServiceId => Names.Hash(new { Environment, Instance, Name });
    public string Container => "4open-" + ServiceId[..20].ToLowerInvariant();
    public string Digest(Package package) => Names.Hash(new { Target = this with { State = "Running" }, package });
}

public sealed record Reading(string Name, string Id, string Generation, string Digest, bool Running,
    bool Managed, string? Health = null, string? Image = null, Metrics? Metrics = null, string? MapShutdown = null);
public sealed record Inventory(string Node, Guid Boot, Guid Session, long Sequence, Guid Journal, Reading[] Services);
public sealed record ActionStep(Guid OperationId, Guid StepId, long Revision, string Action,
    Target Target, string Digest, string? ExpectedId, string? ExpectedGeneration, DateTimeOffset Deadline,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Target? Restore = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Prepared = false);
public sealed record StepResult(Guid OperationId, Guid StepId, string Outcome, Reading? Observed,
    string? PreparedDigest = null, string? Reason = null);
public sealed record Work(ActionStep Step, bool LookupOnly);
public sealed record Handshake(int Version, string Node, string Environment, string Instance, Guid Boot, Guid Journal);
public sealed record Session(Guid Id, int ReportMs, int ExpiresMs);

public interface IDeploymentHub
{
    Task<Session> Open(Handshake hello);
    Task<Work?> Report(Inventory frame);
    Task Complete(StepResult result);
}
