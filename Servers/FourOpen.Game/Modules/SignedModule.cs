using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FourOpen.Game.Modules;

public sealed record ModuleDependency(string Name, int Version, string[] Requires);

/// <summary>Manifest for the single managed reporter role supported by this host.</summary>
public sealed record ModuleManifest(string Name, int Version, int ContractVersion, int StateVersion,
    string EntryPoint, string Phase, string Restore, string Split, string Merge, string[] Permissions,
    ModuleDependency[] Dependencies, string AssemblySha256)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 8
    };

    public static ModuleManifest ForReporter(ReadOnlySpan<byte> dll) => new(
        "population-reporter", 2, 1, 2, "FourOpen.Game.PopulationReporter.Reporter",
        "step.closed", "population-v1-v2", "unsupported", "unsupported",
        ["read.active-main-count", "publish.population.region-sample.v1"],
        [new("FourOpen.Game", 1, ["System.Runtime"]), new("System.Runtime", 10, [])],
        Convert.ToHexString(SHA256.HashData(dll)));

    public byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

    internal static ModuleManifest? Parse(byte[] data) => JsonSerializer.Deserialize<ModuleManifest>(data, Json);

    internal ModuleChange Validate(byte[] image)
    {
        var allowed = ForReporter(image);
        if (!string.Equals(AssemblySha256, allowed.AssemblySha256, StringComparison.OrdinalIgnoreCase))
            return ModuleChange.DigestMismatch;
        if (Name != allowed.Name || EntryPoint != allowed.EntryPoint || Phase != allowed.Phase)
            return ModuleChange.InvalidManifest;
        if (Version != allowed.Version || ContractVersion != allowed.ContractVersion)
            return ModuleChange.IncompatibleVersion;
        if (StateVersion != allowed.StateVersion || Restore != allowed.Restore ||
            Split != allowed.Split || Merge != allowed.Merge)
            return ModuleChange.IncompatibleState;
        if (Permissions.Length != allowed.Permissions.Length ||
            !allowed.Permissions.All(p => Permissions.Contains(p, StringComparer.Ordinal)))
            return ModuleChange.PermissionDenied;
        if (!ValidDependencies(allowed.Dependencies)) return ModuleChange.InvalidDependencies;

        // Check the signed image's real identity and references before loading executable code.
        using var pe = new PEReader(new MemoryStream(image, writable: false));
        if (!pe.HasMetadata || !pe.PEHeaders.IsDll ||
            pe.PEHeaders.CorHeader is not { } header || !header.Flags.HasFlag(CorFlags.ILOnly))
            return ModuleChange.InvalidAssembly;
        var metadata = pe.GetMetadataReader();
        if (!metadata.IsAssembly) return ModuleChange.InvalidAssembly;
        var definition = metadata.GetAssemblyDefinition();
        if (metadata.GetString(definition.Name) != "FourOpen.Game.PopulationReporter" ||
            definition.Version != new Version(Version, 0, 0, 0))
            return ModuleChange.InvalidAssembly;
        var expected = Dependencies.ToDictionary(d => d.Name, d => d.Version, StringComparer.Ordinal);
        foreach (var handle in metadata.AssemblyReferences)
        {
            var reference = metadata.GetAssemblyReference(handle);
            if (!expected.Remove(metadata.GetString(reference.Name), out int version) ||
                reference.Version != new Version(version, 0, 0, 0))
                return ModuleChange.InvalidDependencies;
        }
        return expected.Count == 0 ? ModuleChange.Applied : ModuleChange.InvalidDependencies;
    }

    private bool ValidDependencies(ModuleDependency[] allowed)
    {
        if (Dependencies.Length != allowed.Length) return false;
        var known = allowed.ToDictionary(d => d.Name, StringComparer.Ordinal);
        foreach (var node in Dependencies)
            if (node is null || !known.Remove(node.Name, out var expected) || node.Version != expected.Version ||
                node.Requires.Length != expected.Requires.Length ||
                !expected.Requires.All(name => node.Requires.Contains(name, StringComparer.Ordinal)))
                return false;

        // Each pass must resolve at least one node. Otherwise an edge is unknown or cyclic.
        var resolved = new HashSet<string>(StringComparer.Ordinal);
        while (resolved.Count < Dependencies.Length)
        {
            int before = resolved.Count;
            foreach (var node in Dependencies)
                if (node.Requires.All(resolved.Contains)) resolved.Add(node.Name);
            if (resolved.Count == before) return false;
        }
        return true;
    }
}

/// <summary>Detached ECDSA/SHA-256 signatures over the exact manifest and DLL bytes, both encoded as DER.</summary>
public sealed record SignedModule(byte[] Manifest, string ManifestSha256, byte[] ManifestSignature,
    byte[] Assembly, byte[] AssemblySignature)
{
    internal ModuleChange Verify(byte[]? publicKey, out byte[] image, out ModuleManifest? manifest)
    {
        image = [];
        manifest = null;
        if (publicKey is null) return ModuleChange.InvalidSignature;
        if (Manifest is not { Length: > 0 and <= 16_384 } || Assembly is not { Length: > 0 and <= 4_194_304 })
            return ModuleChange.InvalidManifest;
        if (ManifestSignature is not { Length: > 0 and <= 144 } || AssemblySignature is not { Length: > 0 and <= 144 })
            return ModuleChange.InvalidSignature;

        // Freeze once. Validation, PE inspection and LoadFromStream all see the same bytes.
        byte[] data = Manifest.ToArray();
        image = Assembly.ToArray();
        if (!string.Equals(ManifestSha256, Convert.ToHexString(SHA256.HashData(data)), StringComparison.OrdinalIgnoreCase))
            return ModuleChange.DigestMismatch;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out int read);
            const DSASignatureFormat der = DSASignatureFormat.Rfc3279DerSequence;
            if (read != publicKey.Length || key.KeySize < 256 ||
                !key.VerifyData(data, ManifestSignature, HashAlgorithmName.SHA256, der) ||
                !key.VerifyData(image, AssemblySignature, HashAlgorithmName.SHA256, der))
                return ModuleChange.InvalidSignature;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or PlatformNotSupportedException)
        {
            return ModuleChange.InvalidSignature;
        }

        try
        {
            manifest = ModuleManifest.Parse(data);
            return manifest?.Validate(image) ?? ModuleChange.InvalidManifest;
        }
        catch (JsonException) { return ModuleChange.InvalidManifest; }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or ArgumentException or InvalidOperationException)
        {
            return ModuleChange.InvalidAssembly;
        }
    }
}
