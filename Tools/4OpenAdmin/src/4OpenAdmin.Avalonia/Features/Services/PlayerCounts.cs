using FourOpen.Admin.Client;
using CommunityToolkit.Mvvm.ComponentModel;
using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.Desktop;

public sealed partial class ServiceRowViewModel
{
    [ObservableProperty] private string playerComparison = "";
    internal bool CountsVerified { get; private set; }
    private (Guid Epoch, long Generation, string Links, DateTimeOffset Since)? _difference;

    private ServiceIssue? ComparePlayers(MonitoringFrame frame, Service service)
    {
        CountsVerified = false;
        PlayerComparison = "";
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
                || !OperationImpact.IsFresh(sample.ReceivedAt, frame.ServerNow)) return null;
            if (sample.ReceivedAt < earliest) earliest = sample.ReceivedAt;
            if (sample.ReceivedAt > latest) latest = sample.ReceivedAt;
            // Users counts main characters. ActiveUsers includes accounts seen earlier.
            if (member.Id != service.Id) maps += sample.Users;
        }
        var world = frame.Samples[service.Id].Users;
        if (latest - earliest > TimeSpan.FromSeconds(2)) return null;
        CountsVerified = maps == world;
        if (CountsVerified) return null;

        // A login can land between monitor replies. Require new readings from every service.
        var links = string.Join(",", members.Select(m => $"{m.Id}/{m.LinkGeneration}"));
        var since = previous is { } p && p.Epoch == frame.Cursor.ServerEpoch &&
            p.Generation == frame.Generation && p.Links == links ? p.Since : latest;
        _difference = (frame.Cursor.ServerEpoch, frame.Generation, links, since);
        if (earliest - since < TimeSpan.FromSeconds(3)) return null;
        PlayerComparison = string.Join("\n", members.Select(member =>
        {
            var sample = frame.Samples[member.Id];
            return $"{member.Name}   ·   {sample.Users}   ·   {sample.ReceivedAt.ToLocalTime():HH:mm:ss}";
        }));
        return new(new(ServiceIssueCode.PlayerMismatch), "Nesouhlasí počet hráčů",
            $"World hlásí {world}, mapy celkem {maps}. Ověřte registraci postav ve Worldu.", true, "Porovnat počty");
    }
}
