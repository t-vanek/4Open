using CommunityToolkit.Mvvm.ComponentModel;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.Desktop;

public sealed record RegistrationRow(string Name, MapRegistration Registration)
{
    public bool Missing => Registration.State == CheckState.Unmet;
    public string Status => Registration.State switch
    {
        CheckState.Satisfied => "Registrována",
        CheckState.Unmet => "Chybí registrace",
        _ => "Neověřeno"
    };
    public string Count => Registration.Players?.ToString() ?? "—";
    public string Time => Registration.MeasuredAt?.ToLocalTime().ToString("HH:mm:ss") ?? "—";
}

public sealed partial class ServicesViewModel
{
    [ObservableProperty] private RegistrationRow[] registrations = [];
    [ObservableProperty] private string registrationTitle = "", policyExplanation = "";

    private static string Summarize(RegistrationRow[] rows, ServiceRowViewModel selected)
    {
        if (rows.Length == 0 || selected.Advice?.Reason is not (PolicyReason.None or PolicyReason.MonitorOnly))
            return selected.Reason;
        if (rows.Any(r => r.Missing))
            return "World neeviduje všechny Mapy z přehledu. U spuštěných Map ověřte spojení a číslo instance.";
        if (rows.Any(r => r.Registration.State == CheckState.Unknown))
            return "Čekáme na aktuální seznam registrací z Worldu.";
        return selected.Reason;
    }

    private static IEnumerable<RegistrationRow> RegistrationRows(MonitoringFrame frame, Service selected)
    {
        if (frame.Source != MonitoringSource.Live ||
            selected.TypeId is not (Proto.SVRGRP_MAPSVR or Proto.SVRGRP_WORLDSVR)) yield break;

        var group = frame.Services.Values.Where(s => s.GroupId == selected.GroupId);
        bool showWorld = selected.TypeId == Proto.SVRGRP_WORLDSVR;
        var worlds = showWorld ? [selected] : group.Where(s => s.TypeId == Proto.SVRGRP_WORLDSVR)
            .OrderBy(s => s.InstanceId).ToArray();
        foreach (var world in worlds)
        {
            var sample = frame.Samples.GetValueOrDefault(world.Id);
            if (sample?.RegisteredMaps == null) continue;
            if (!showWorld)
            {
                yield return new(world.Name, MapRegistration.Read(frame, selected, world));
                continue;
            }

            var maps = group.Where(s => s.TypeId == Proto.SVRGRP_MAPSVR).OrderBy(s => s.InstanceId).ToArray();
            foreach (var map in maps)
                yield return new($"{map.Name} · #{map.InstanceId}", MapRegistration.Read(frame, map, world));
            if (!WorldRegistration.IsCurrent(world, sample, frame.ServerNow)) continue;
            foreach (var row in sample.RegisteredMaps.OrderBy(r => r.InstanceId))
                if (!maps.Any(map => map.InstanceId == row.InstanceId))
                    yield return new($"Mapa #{row.InstanceId} · mimo přehled",
                        new(CheckState.Satisfied, row.RegisteredPlayers, sample.ReceivedAt, row.RegistrationGeneration));
        }
    }
}
