using System.Globalization;
using FourOpen.Communication;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace FourOpen.Game.Configuration;

/// <summary>Local, structural validation of the GameWorld laboratory profile. This does not resolve
/// secrets, approve packages, verify live inventory or authorize a deployment.</summary>
public sealed class GameWorldManifest
{
    public required string ApiVersion { get; init; }
    public required string Kind { get; init; }
    public required Header Metadata { get; init; }
    public required Definition Spec { get; init; }

    public sealed class Header
    {
        public required string Name { get; init; }
        public required string Environment { get; init; }
        public required long BaseRevision { get; init; }
    }

    public sealed class Definition
    {
        public required string PackageSet { get; init; }
        public required string GameProfile { get; init; }
        public required RuntimeSettings Runtime { get; init; }
        public required byte[] Channels { get; init; }
        public required DatabaseRef Database { get; init; }
        public required PlacementPolicy Placement { get; init; }
        public required Service[] Services { get; init; }
        public required SimulationSettings Simulation { get; init; }
        public required RecoveryPolicy Recovery { get; init; }
    }

    public sealed class RuntimeSettings
    {
        public required string Engine { get; init; }
        public required int WorkerThreads { get; init; }
        public required MailboxLimits Mailbox { get; init; }
        public required int MaxMessagesPerTurn { get; init; }
    }

    public sealed class MailboxLimits
    {
        public required int MaxMessagesPerRegion { get; init; }
        public required long MaxBytesPerRegion { get; init; }
        public required int ReservedCompletionSlots { get; init; }
    }

    public sealed class DatabaseRef
    {
        public required string ConnectionRef { get; init; }
    }

    public sealed class PlacementPolicy
    {
        public required string[] EligibleNodes { get; init; }
        public required int MaxHosts { get; init; }
        public required int MinHosts { get; init; }
    }

    public sealed class Service
    {
        public required string Name { get; init; }
        public required string Role { get; init; }
        public required string Scope { get; init; }
        public required int Replicas { get; init; }
        public required PopulationSettings Settings { get; init; }
    }

    public sealed class PopulationSettings
    {
        public required int MaxSampleAgeSeconds { get; init; }
    }

    public sealed class SimulationSettings
    {
        public required Module[] Modules { get; init; }
        public required string Partitioning { get; init; }
        public required int CellSize { get; init; }
        public required int VisibilityRadiusCells { get; init; }
        public required string TimingProfile { get; init; }
        public required int TargetStepMs { get; init; }
        public required PlannerPolicy Planner { get; init; }
    }

    public sealed class Module
    {
        public required string Name { get; init; }
        public required ReporterSettings Settings { get; init; }
    }

    public sealed class ReporterSettings
    {
        public required int SampleIntervalSeconds { get; init; }
    }

    public sealed class PlannerPolicy
    {
        public required string Mode { get; init; }
        public required int SampleWindowSeconds { get; init; }
        public required int ConsecutiveWindows { get; init; }
        public required decimal SplitAtP95Fraction { get; init; }
        public required decimal MergeBelowP95Fraction { get; init; }
        public required int CooldownSeconds { get; init; }
        public required int MaxConcurrentChanges { get; init; }
    }

    public sealed class RecoveryPolicy
    {
        public required string Boundary { get; init; }
        public required int CheckpointSeconds { get; init; }
        public required string OnAuthorityLoss { get; init; }
    }

    public static GameWorldManifest Read(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml) || yaml.Length > 65536)
            throw new InvalidDataException("Invalid GameWorld manifest size");

        GameWorldManifest manifest;
        try
        {
            CheckDocument(yaml);
            manifest = new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance)
                .WithDuplicateKeyChecking().WithEnforceNullability().WithEnforceRequiredMembers()
                .WithTypeConverter(new Numbers())
                .Build().Deserialize<GameWorldManifest>(yaml);
        }
        catch (YamlException e)
        {
            // A malformed scalar may contain a connection string. Never echo parser input.
            throw new InvalidDataException($"Invalid GameWorld YAML at line {e.Start.Line}, column {e.Start.Column}");
        }
        catch (InvalidOperationException)
        {
            // YamlDotNet 16.3's scanner can raise this for an unterminated inline list or mapping.
            throw new InvalidDataException("Malformed GameWorld YAML structure");
        }
        if (manifest is not { ApiVersion: "4open.io/v2", Kind: "GameWorld", Metadata.BaseRevision: >= 0 })
            throw new InvalidDataException("Invalid GameWorld version, kind or base revision");
        manifest.Validate();
        return manifest;
    }

    // YAML 1.1 otherwise accepts octal revisions (012 means 10) and hexadecimal channel numbers.
    private sealed class Numbers : IYamlTypeConverter
    {
        public bool Accepts(Type type) => type == typeof(byte) || type == typeof(int) ||
            type == typeof(long) || type == typeof(decimal);

        public object ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer)
        {
            var scalar = parser.Consume<Scalar>();
            string value = scalar.Value;
            var culture = CultureInfo.InvariantCulture;
            if (scalar.Style == ScalarStyle.Plain && value.Length > 0 &&
                (value.Length == 1 || value[0] != '0' || value[1] == '.'))
            {
                if (type == typeof(byte) && byte.TryParse(value, NumberStyles.None, culture, out var channel)) return channel;
                if (type == typeof(int) && int.TryParse(value, NumberStyles.None, culture, out var limit)) return limit;
                if (type == typeof(long) && long.TryParse(value, NumberStyles.None, culture, out var number)) return number;
                if (type == typeof(decimal) && value.Length <= 30 &&
                    decimal.TryParse(value, NumberStyles.AllowDecimalPoint, culture, out var fraction)) return fraction;
            }
            throw new YamlException(scalar.Start, scalar.End, "Expected a decimal number");
        }

        public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer) =>
            throw new NotSupportedException();
    }

    private static void CheckDocument(string yaml)
    {
        var parser = new Parser(new StringReader(yaml));
        int depth = 0, documents = 0;
        while (parser.MoveNext())
        {
            switch (parser.Current)
            {
                case DocumentStart: documents++; break;
                case AnchorAlias or NodeEvent { Tag.IsEmpty: false } or NodeEvent { Anchor.IsEmpty: false }:
                    throw new InvalidDataException("GameWorld YAML references and tags disabled");
                // Null for a numeric value would otherwise become zero, a valid initial revision.
                case Scalar { Style: ScalarStyle.Plain, Value: "" or "~" or "null" or "Null" or "NULL" }:
                    throw new InvalidDataException("GameWorld fields cannot be null");
                case MappingStart or SequenceStart:
                    if (++depth > 12) throw new InvalidDataException("GameWorld YAML depth exceeded");
                    break;
                case MappingEnd or SequenceEnd: depth--; break;
            }
        }
        if (documents != 1) throw new InvalidDataException("Expected one GameWorld document");
    }

    private void Validate()
    {
        if (!Names.Valid(Metadata.Name) || !Names.Valid(Metadata.Environment) ||
            !Names.Valid(Spec.PackageSet) || !Names.Valid(Spec.Database.ConnectionRef))
            throw new InvalidDataException("Invalid GameWorld name, environment, package set or database reference");

        var channels = Spec.Channels;
        if (channels.Length == 0 || channels.Distinct().Count() != channels.Length)
            throw new InvalidDataException("GameWorld requires distinct channels");
        var placement = Spec.Placement;
        var nodes = placement.EligibleNodes;
        if (!nodes.All(Names.Valid) || nodes.Distinct(StringComparer.Ordinal).Count() != nodes.Length ||
            placement.MinHosts < 1 || placement.MaxHosts < placement.MinHosts || placement.MaxHosts > nodes.Length)
            throw new InvalidDataException("Invalid GameWorld nodes or host limits");

        var runtime = Spec.Runtime;
        var queue = runtime.Mailbox;
        // Even a minimal layout with one region per channel must have representable totals.
        // Actual region counts and per-node resource budgets are inventory checks for the planner.
        if (runtime.Engine != "4Open.Game.Runtime" || runtime.WorkerThreads is < 1 or > 256 ||
            queue.ReservedCompletionSlots < 1 || queue.ReservedCompletionSlots >= queue.MaxMessagesPerRegion ||
            queue.MaxBytesPerRegion < queue.MaxMessagesPerRegion ||
            queue.MaxBytesPerRegion > long.MaxValue / channels.Length ||
            queue.MaxMessagesPerRegion > int.MaxValue / channels.Length ||
            runtime.MaxMessagesPerTurn < 1 || runtime.MaxMessagesPerTurn > queue.MaxMessagesPerRegion)
            throw new InvalidDataException("Invalid GameWorld runtime or mailbox limits");

        var simulation = Spec.Simulation;
        if (Spec.GameProfile != "current-client" || simulation.Partitioning != "adaptive" ||
            simulation.CellSize != 64 || simulation.VisibilityRadiusCells != 1 ||
            simulation.TimingProfile != "reference" || simulation.TargetStepMs < 1)
            throw new InvalidDataException("Unsupported GameWorld simulation or client profile");

        if (Spec.Services is not [{ Name: "population", Role: "service", Scope: "world", Replicas: > 0 } service] ||
            service.Replicas > placement.MaxHosts ||
            simulation.Modules is not [{ Name: "population-reporter", Settings.SampleIntervalSeconds: > 0 } reporter] ||
            reporter.Settings.SampleIntervalSeconds >= service.Settings.MaxSampleAgeSeconds)
            throw new InvalidDataException("Invalid GameWorld population service, replicas or reporter");

        var planner = simulation.Planner;
        if (planner.Mode is not ("Observe" or "Assisted" or "Automatic") ||
            planner.SampleWindowSeconds < 1 || planner.ConsecutiveWindows < 1 || planner.CooldownSeconds < 1 ||
            planner.MergeBelowP95Fraction <= 0 || planner.MergeBelowP95Fraction >= planner.SplitAtP95Fraction ||
            planner.SplitAtP95Fraction > 1 || planner.MaxConcurrentChanges < 1)
            throw new InvalidDataException("Invalid GameWorld planner policy");
        if (Spec.Recovery is not { Boundary: "region", CheckpointSeconds: > 0, OnAuthorityLoss: "pause" })
            throw new InvalidDataException("Invalid GameWorld recovery policy");
    }
}
