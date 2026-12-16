using System.Data;
using FourOpen.Agent.Contracts;
using Microsoft.EntityFrameworkCore;
using static FourOpen.Orchestrator.Contracts.V2.InstanceServiceKind;

namespace FourOpen.Orchestrator.Host;

public sealed record ControlRoute(byte Group, byte ServerId);

public sealed record InstanceServiceOptions(InstanceServiceKind Kind, byte Group, byte ServerId)
{
    public string? Name { get; init; }
    public ControlRoute? Ct { get; init; }
    internal uint Address => AgentProtocol.Address(Group, (byte)Kind, ServerId);
    internal uint? Route(AgentOptions node) => Kind == Patch ? (uint)node.ServiceId :
        Ct == null ? null : AgentProtocol.Address(Ct.Group, (byte)Kind, Ct.ServerId);
}

internal static class InstanceRegistry
{
    // Agent v1 always observes local Patch 1. PatchServerId belongs to the host's CT routing table.
    internal static InstanceServiceOptions[] Definitions(AgentOptions node) =>
        node.Services ?? [new(Patch, 0, 1)];

    internal static void Validate(AgentOptions node)
    {
        var items = Definitions(node);
        if (items.Length is 0 or > AgentProtocol.MaxServices || items.Any(s => s == null || !Enum.IsDefined(s.Kind) ||
                s.Ct != null && (s.Kind == Patch || s.Ct.ServerId == 0 || (s.Group == 0) != (s.Ct.Group == 0)) ||
                s.ServerId == 0 || (s.Kind is World or Map) != (s.Group != 0) ||
                s.Name != null && (string.IsNullOrWhiteSpace(s.Name) || s.Name.Length > 64 ||
                    s.Name != s.Name.Trim() || s.Name.Any(char.IsControl))) ||
            items.DistinctBy(s => (s.Kind, s.Group, s.ServerId)).Count() != items.Length)
            throw new InvalidOperationException($"Invalid or duplicate service in instance {node.NodeName}.");
        if (items.Count(s => s.Kind == Patch) != 1 || items.Single(s => s.Kind == Patch).ServerId != 1)
            throw new InvalidOperationException("Agent v1 requires one local Patch with ServerId 1.");
        if (items.Where(s => s.Group != 0).GroupBy(s => s.Group).Any(g => g.Count(s => s.Kind == World) != 1))
            throw new InvalidOperationException("Each game group must contain exactly one World in this instance.");
    }

    internal static async Task CheckCertificate(ControlDb db, AgentOptions node, string pin)
    {
        if (await db.AgentBindings.AnyAsync(b => b.Fingerprint == pin && b.NodeId != node.NodeId))
            throw new InvalidOperationException("Certificate already approved for another instance.");
    }

    // Also called for a CLI approval without a running host. Never reconfigure an existing inventory there.
    internal static async Task EnsureRegistered(ControlDb db, AgentOptions node, bool synchronize = false)
    {
        Validate(node);
        var instance = await db.Instances.Include(i => i.Services).SingleOrDefaultAsync(i => i.NodeId == node.NodeId);
        if (instance == null)
        {
            if (await db.Instances.AnyAsync(i => i.EnvironmentId == node.EnvironmentId && i.PatchRoute == node.ServiceId) ||
                await db.AgentBindings.AnyAsync(b => b.NodeId == node.NodeId &&
                    (b.EnvironmentId != node.EnvironmentId || b.ServiceId != node.ServiceId)) ||
                await db.AgentProbes.AnyAsync(r => r.NodeId == node.NodeId &&
                    !db.AgentBindings.Any(b => b.NodeId == r.NodeId && b.EnvironmentId == r.EnvironmentId)))
                throw new InvalidOperationException("Instance identity conflicts with historical registrations or checks.");
            instance = new() { NodeId = node.NodeId, EnvironmentId = node.EnvironmentId, PatchRoute = node.ServiceId };
            db.Instances.Add(instance);
        }
        if (instance.EnvironmentId != node.EnvironmentId || instance.PatchRoute != node.ServiceId)
            throw new InvalidOperationException("An instance cannot move between environments or Patch routes.");
        if (!synchronize && instance.Revision > 0) return;

        var existing = instance.Services.ToDictionary(s => (s.Kind, s.Group, s.ServerId));
        var active = new HashSet<Guid>();
        var worlds = new Dictionary<byte, Guid>();
        var changed = instance.Name != node.NodeName;
        foreach (var item in Definitions(node).OrderBy(s => s.Kind == Map))
        {
            if (!existing.TryGetValue((item.Kind, item.Group, item.ServerId), out var service))
            {
                service = new() { NodeId = node.NodeId, Kind = item.Kind, Group = item.Group, ServerId = item.ServerId };
                instance.Services.Add(service);
            }
            if (item.Kind == World) worlds.Add(item.Group, service.Id);
            Guid? parent = item.Kind == Map ? worlds[item.Group] : null;
            if (service.WorldId != null && service.WorldId != parent)
                throw new InvalidOperationException("A registered Map cannot be reassigned to another World.");
            var name = item.Name ?? $"{item.Kind} {item.ServerId}";
            changed |= !service.Active || service.Name != name;
            service.WorldId = parent;
            service.Name = name;
            service.Active = true;
            active.Add(service.Id);
        }
        foreach (var removed in instance.Services.Where(s => s.Active && !active.Contains(s.Id)))
        {
            removed.Active = false;
            changed = true;
        }
        if (!changed) return;
        instance.Name = node.NodeName;
        instance.Revision++;
        db.Audit.Add(new(null, "Instance.Inventory", instance.Revision == 1 ? "Registered" : "Updated", node.NodeId));
    }

    internal static async Task Synchronize(ControlDb db, AgentOptions? options)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        // Keep even revoked 0.5.0 bindings reserved. Never choose between conflicting historical owners.
        var bindings = await db.AgentBindings.AsNoTracking().ToListAsync();
        if (bindings.DistinctBy(b => b.NodeId).Count() != bindings.Count ||
            bindings.Where(b => b.Fingerprint != null).GroupBy(b => b.Fingerprint).Any(g => g.Count() > 1))
            throw new InvalidOperationException("Ambiguous historical agent registrations. Check instance IDs and certificates.");
        foreach (var binding in bindings)
        {
            var owner = await db.Instances.FindAsync(binding.NodeId);
            if (owner == null)
                db.Instances.Add(new() { NodeId = binding.NodeId, EnvironmentId = binding.EnvironmentId, PatchRoute = binding.ServiceId });
            else if (owner.EnvironmentId != binding.EnvironmentId || owner.PatchRoute != binding.ServiceId)
                throw new InvalidOperationException("Agent binding conflicts with the registered instance.");
        }
        await db.SaveChangesAsync();
        if (options != null)
            foreach (var node in options.Instances())
            {
                await EnsureRegistered(db, node, synchronize: true);
                await db.SaveChangesAsync();
            }
        await tx.CommitAsync();
    }

    internal static async Task<InstanceInventory?> Read(ControlDb db, AgentOptions node, CancellationToken token)
    {
        var instance = await db.Instances.AsNoTracking().Include(i => i.Services.Where(s => s.Active))
            .SingleOrDefaultAsync(i => i.NodeId == node.NodeId && i.EnvironmentId == node.EnvironmentId &&
                i.PatchRoute == node.ServiceId && i.Revision > 0, token);
        if (instance == null) return null;
        return new(instance.NodeId, instance.EnvironmentId, instance.Name, instance.Revision,
            instance.Services.OrderBy(s => s.Group).ThenBy(s => s.Kind).ThenBy(s => s.ServerId)
                .Select(s => new InstanceService(s.Id, s.Kind, s.Group, s.ServerId, s.Name, s.WorldId,
                    s.Kind == Patch)).ToArray());
    }
}
