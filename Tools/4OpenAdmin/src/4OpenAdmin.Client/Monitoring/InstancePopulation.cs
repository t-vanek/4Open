using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.Client;

/// <summary>One count per visible World. A partial set cannot establish a total.</summary>
public sealed record InstancePopulation(IReadOnlyDictionary<byte, uint?> ByGroup, uint? Total)
{
    public static InstancePopulation Read(MonitoringFrame frame, IEnumerable<byte> groups)
    {
        var worlds = frame.Services.Values.Where(s => s.TypeId == Proto.SVRGRP_WORLDSVR).ToLookup(s => s.GroupId);
        var counts = new Dictionary<byte, uint?>();
        foreach (var group in groups.Where(g => g != 0).Distinct())
        {
            var candidates = worlds[group].Take(2).ToArray();
            counts[group] = null;
            if (frame.Source != MonitoringSource.Live || candidates.Length != 1) continue;
            var world = candidates[0];
            if (ServiceHealthEvaluator.Evaluate(frame, world).Response == ServiceResponse.Healthy &&
                frame.Samples.TryGetValue(world.Id, out var sample) && sample.LinkGeneration == world.LinkGeneration &&
                sample.ReceivedAt <= frame.ServerNow && OperationImpact.IsFresh(sample.ReceivedAt, frame.ServerNow))
                counts[group] = sample.Users;
        }
        var sum = counts.Values.Sum(n => (long)n.GetValueOrDefault());
        return new(counts, counts.Count > 0 && counts.Values.All(n => n.HasValue) && sum <= uint.MaxValue ? (uint)sum : null);
    }
}
