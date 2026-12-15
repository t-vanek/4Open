using FourOpen.Admin.Client;
using FourOpen.Control.Contracts.V2;
using TControl.Protocol;

namespace FourOpen.Admin.Desktop;

public sealed partial class ServiceRowViewModel
{
    private (Guid Epoch, long Generation, string Links, DateTimeOffset Since)? _difference;

    private ServiceIssue? ComparePlayers(MonitoringFrame frame, Service service)
    {
        var previous = _difference;
        _difference = null;
        if (service.TypeId != Proto.SVRGRP_WORLDSVR || frame.Source != MonitoringSource.Live) return null;
        var members = frame.Services.Values.Where(s => s.GroupId == service.GroupId &&
            s.TypeId is Proto.SVRGRP_WORLDSVR or Proto.SVRGRP_MAPSVR).OrderBy(s => s.Id).ToArray();
        if (members.Length < 2 || members.Count(s => s.TypeId == Proto.SVRGRP_WORLDSVR) != 1) return null;

        var earliest = DateTimeOffset.MaxValue;
        var latest = DateTimeOffset.MinValue;
        long maps = 0;
        foreach (var member in members)
        {
            if (ServiceHealthEvaluator.Evaluate(frame, member) is not { Response: ServiceResponse.Healthy, IsProblem: false }
                || !frame.Samples.TryGetValue(member.Id, out var sample)
                || frame.ServerNow - sample.ReceivedAt > TimeSpan.FromSeconds(5)) return null;
            if (sample.ReceivedAt < earliest) earliest = sample.ReceivedAt;
            if (sample.ReceivedAt > latest) latest = sample.ReceivedAt;
            // Users counts main characters. ActiveUsers includes accounts seen earlier.
            if (member.Id != service.Id) maps += sample.Users;
        }
        var world = frame.Samples[service.Id].Users;
        if (maps == world || latest - earliest > TimeSpan.FromSeconds(2)) return null;

        // A login can land between monitor replies. Require new readings from every service.
        var links = string.Join(",", members.Select(m => $"{m.Id}/{m.LinkGeneration}"));
        var since = previous is { } p && p.Epoch == frame.Cursor.ServerEpoch &&
            p.Generation == frame.Generation && p.Links == links ? p.Since : latest;
        _difference = (frame.Cursor.ServerEpoch, frame.Generation, links, since);
        return earliest - since < TimeSpan.FromSeconds(3) ? null :
            new("Nesouhlasí počet hráčů", $"World hlásí {world}, mapy celkem {maps}. Ověřte registraci postav ve Worldu.", 3, true);
    }
}
