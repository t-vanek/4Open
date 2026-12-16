using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.Client;

public readonly record struct MapRegistration(CheckState State, uint? Players, DateTimeOffset? MeasuredAt, long? Generation = null)
{
    public static MapRegistration Read(MonitoringFrame frame, Service map, Service world)
    {
        if (frame.Source != MonitoringSource.Live || map.TypeId != Proto.SVRGRP_MAPSVR ||
            world.TypeId != Proto.SVRGRP_WORLDSVR || map.GroupId != world.GroupId ||
            !frame.Samples.TryGetValue(world.Id, out var sample) ||
            !WorldRegistration.IsCurrent(world, sample, frame.ServerNow, map.ConnectedAtUtc))
            return new(CheckState.Unknown, null, null);

        var match = sample.RegisteredMaps!.FirstOrDefault(row => row.InstanceId == map.InstanceId);
        return match == null ? new(CheckState.Unmet, null, sample.ReceivedAt)
            : new(CheckState.Satisfied, match.RegisteredPlayers, sample.ReceivedAt, match.RegistrationGeneration);
    }
}
