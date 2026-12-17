using FourOpen.Communication;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace FourOpen.Orchestrator.Host.Infrastructure;

public sealed class Manifest
{
    public string ApiVersion { get; set; } = "";
    public string Kind { get; set; } = "";
    public Header Metadata { get; set; } = new();
    public Definition Spec { get; set; } = new();
    public sealed class Header
    {
        public string Name { get; set; } = "";
        public string Environment { get; set; } = "";
        public long BaseRevision { get; set; } = -1;
    }
    public sealed class Definition
    {
        public string PackageSet { get; set; } = "";
        public DatabaseRef Database { get; set; } = new();
        public Policy Reconciliation { get; set; } = new();
        public Service[] Services { get; set; } = [];
        public Group[] Groups { get; set; } = [];
    }
    public sealed class DatabaseRef { public string ConnectionRef { get; set; } = ""; }
    public sealed class Policy
    {
        public string Mode { get; set; } = "Assisted";
        public string StoppedService { get; set; } = "RequireApproval";
        public string MissingContainer { get; set; } = "RequireApproval";
        public string ConfigurationDrift { get; set; } = "Notify";
    }
    public sealed class Group
    {
        public byte Id { get; set; }
        public string? Name { get; set; }
        public Service World { get; set; } = new();
        public Service[] Maps { get; set; } = [];
    }
    public sealed class Service
    {
        public string Name { get; set; } = "";
        public string Node { get; set; } = "";
        public string? Type { get; set; }
        public string State { get; set; } = "";
        public byte ServerId { get; set; } = 1;
        public Resource Resources { get; set; } = new();
        public Settings Configuration { get; set; } = new();
    }
    public sealed class Settings { public List<byte> Channels { get; set; } = []; }
    public sealed class Resource
    {
        public int Cpu { get; set; }
        public string? Memory { get; set; }
        internal int MemoryLimit()
        {
            if (Memory == null) return 0;
            if (Memory.Length <= 3 || !int.TryParse(Memory[..^3], out int units) || units < 1)
                throw new InvalidDataException("Invalid memory limit");
            return Memory[^3..] switch
            {
                "MiB" when units >= 6 => units,
                "GiB" when units <= 1024 => units * 1024,
                _ => throw new InvalidDataException("Expected MiB or GiB")
            };
        }
    }

    public static Manifest Read(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml) || yaml.Length > 65536) throw new InvalidDataException("Invalid manifest size");
        var parser = new Parser(new StringReader(yaml));
        int depth = 0, documents = 0;
        while (parser.MoveNext())
        {
            switch (parser.Current)
            {
                case DocumentStart: documents++; break;
                case AnchorAlias or NodeEvent { Tag.IsEmpty: false } or NodeEvent { Anchor.IsEmpty: false }:
                    throw new InvalidDataException("YAML references and tags disabled");
                case MappingStart or SequenceStart:
                    if (++depth > 12) throw new InvalidDataException("Manifest depth");
                    break;
                case MappingEnd or SequenceEnd: depth--; break;
            }
        }
        if (documents != 1) throw new InvalidDataException("Expected one manifest");
        var m = new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance)
            .WithDuplicateKeyChecking().WithEnforceNullability().Build().Deserialize<Manifest>(yaml);
        if (m is not { ApiVersion: "4open.io/v1", Kind: "GameInstance", Metadata.BaseRevision: >= 0 })
            throw new InvalidDataException("Invalid version, kind or base revision");
        return m;
    }

    // Change only the revision scalar. Preserve comments, key order and inline lists in the editor.
    public static string Editable(string yaml, long revision)
    {
        _ = Read(yaml);
        var stream = new YamlDotNet.RepresentationModel.YamlStream();
        stream.Load(new StringReader(yaml));
        var value = stream.Documents.Single().RootNode["metadata"]["baseRevision"];
        var start = checked((int)value.Start.Index);
        var end = checked((int)value.End.Index);
        var next = yaml[..start] + revision.ToString(System.Globalization.CultureInfo.InvariantCulture) + yaml[end..];
        if (Read(next).Metadata.BaseRevision != revision) throw new InvalidDataException("Unable to rebase manifest");
        return next;
    }

    public string Export(long revision)
    {
        Metadata.BaseRevision = revision;
        return new SerializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance)
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull).DisableAliases().Build().Serialize(this);
    }

    public Target[] Resolve(Catalog catalog)
    {
        if (Spec == null || Spec.Database == null || Spec.Services == null || Spec.Groups == null ||
            !Names.Valid(Spec.PackageSet) || catalog.Environment != Metadata.Environment || catalog.Instance != Metadata.Name ||
            Spec.Database.ConnectionRef != catalog.ConnectionRef || !catalog.Sets.ContainsKey(Spec.PackageSet) ||
            Spec.Reconciliation is not { Mode: "Observe" or "Assisted" or "Automatic",
                StoppedService: "RequireApproval" or "Restart", MissingContainer: "RequireApproval", ConfigurationDrift: "Notify" })
            throw new InvalidDataException("Unapproved instance, package set, database or policy");

        var targets = new List<Target>();
        var ports = new HashSet<(string,int)>();
        void Add(Service? s, string type, byte group)
        {
            if (s == null || s.Configuration?.Channels == null || s.Resources == null) throw new InvalidDataException("Null service field");
            if (s.Type != null && s.Type != type) throw new InvalidDataException("Invalid service type");
            var t = new Target(Metadata.Environment, Metadata.Name, s.Name, s.Node, type, group, s.ServerId,
                Spec.PackageSet, s.State, s.Configuration.Channels.ToArray(), s.Resources.Cpu, s.Resources.MemoryLimit());
            var p = catalog.Resolve(t);
            if (p.PublishedPort != 0 && !ports.Add((t.Node, p.PublishedPort))) throw new InvalidDataException("Port collision");
            targets.Add(t);
        }
        foreach (var s in Spec.Services) Add(s, s?.Type ?? "", 0);
        foreach (var g in Spec.Groups)
        {
            if (g == null || g.Maps == null) throw new InvalidDataException("Null group");
            Add(g.World, "World", g.Id);
            foreach (var map in g.Maps)
            {
                if (map?.State == "Running" && g.World.State != "Running") throw new InvalidDataException("World must run");
                Add(map, "Map", g.Id);
            }
        }
        if (targets.Count > 256 || targets.DistinctBy(t => t.Name).Count() != targets.Count ||
            targets.DistinctBy(t => (t.Type, t.Group, t.Number)).Count() != targets.Count ||
            Spec.Groups.DistinctBy(g => g.Id).Count() != Spec.Groups.Length)
            throw new InvalidDataException("Duplicate service, group or capacity exceeded");
        return targets.ToArray();
    }
}
