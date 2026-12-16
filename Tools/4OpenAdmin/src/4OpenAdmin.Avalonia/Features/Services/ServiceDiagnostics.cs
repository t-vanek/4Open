using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.Desktop;

public sealed record ConditionRow(uint Id, string Target, string Explanation, bool Warning, bool Available);

public sealed partial class ServiceRowViewModel
{
    internal ServiceMetricsHistory Metrics { get; } = new();
    [ObservableProperty] private string suggestion = "", reason = "", dependencies = "";
    [ObservableProperty] private bool needsReview, topology;
    internal ServiceAdvice? Advice { get; private set; }

    internal void UpdatePolicy(MonitoringFrame frame)
    {
        Advice = frame.Source == MonitoringSource.Live ? frame.Advice.GetValueOrDefault(Id) : null;
        bool Unverified(DependencyCheck check) => check.Kind == DependencyKind.RequiresRegistration &&
            check.State is CheckState.Satisfied or CheckState.Unmet &&
            (!frame.Services.TryGetValue(check.TargetId, out var world) ||
             MapRegistration.Read(frame, frame.Services[Id], world).State != check.State);
        if (Advice?.Checks.Any(Unverified) == true)
        {
            Advice = Advice with
            {
                Checks = Advice.Checks.Select(check => Unverified(check)
                    ? check with { State = CheckState.Unknown } : check).ToArray(),
                Recommendation = Recommendation.Unknown, Reason = PolicyReason.DependencyUnknown
            };
        }
        NeedsReview = Advice?.Recommendation is Recommendation.Blocked or Recommendation.Degraded or
            Recommendation.CheckService or Recommendation.RepairSetting or Recommendation.Unknown ||
            Advice?.Checks.Any(x => x.State is not (CheckState.Satisfied or CheckState.Informational)) == true;
        Suggestion = Advice?.Recommendation switch
        {
            Recommendation.Observe when Advice.Reason == PolicyReason.RestartOff => "Restart vypnutý",
            Recommendation.Observe when Advice.Reason == PolicyReason.AutoStartOff => "AutoStart vypnutý",
            Recommendation.Observe => "Bez zásahu",
            Recommendation.WouldStart => "Lze spustit",
            Recommendation.Wait => "Vyčkat",
            Recommendation.Blocked => "Nespouštět",
            Recommendation.Degraded => "Omezení",
            Recommendation.Maintenance => "Údržba",
            Recommendation.CheckService => "Prověřit",
            Recommendation.RepairSetting => "Opravit uložení",
            _ => "Neověřeno"
        };
        Reason = Advice?.Reason switch
        {
            PolicyReason.Stale => "Cyklus monitoringu je opožděný.",
            PolicyReason.MonitorOnly => "Orchestrator sleduje spojení. Proces spravuje jiný systém.",
            PolicyReason.AutoStartOff => "Globální AutoStart je vypnutý.",
            PolicyReason.RestartOff => "Automatický restart této služby je vypnutý.",
            PolicyReason.RestartNotSaved => "Nastavení restartu se nepodařilo uložit. Prověřte poslední zásah.",
            PolicyReason.InProgress => "Probíhá změna stavu služby nebo skupiny.",
            PolicyReason.Cooldown => "Ještě neuplynula prodleva před dalším spuštěním.",
            PolicyReason.ConnectedWhileStopped => "Proces je zastavený, ale spojení trvá. Prověřte identitu služby.",
            PolicyReason.Disconnected => "Chybí spojení s Orchestratorem.",
            PolicyReason.Timeout => "Služba neodpovídá déle než 60 sekund.",
            PolicyReason.MissingResponse => "Chybí ověřená odpověď z aktuálního spojení.",
            PolicyReason.Cycle => "Pravidla spouštění tvoří cyklus. Zkontrolujte konfiguraci.",
            PolicyReason.Dependency => "Zkontrolujte nesplněné podmínky níže.",
            PolicyReason.Maintenance => "Konfigurace označuje službu pro simulaci údržby.",
            PolicyReason.WorldRestartDisabled => "Ruční spuštění vyžaduje povolený restart Worldu v této skupině.",
            PolicyReason.UnverifiedProcess => "Stav procesu nelze potvrdit.",
            PolicyReason.DependencyUnknown when Advice.Checks.Any(x =>
                x.Kind == DependencyKind.RequiresRegistration && x.State == CheckState.Unknown) =>
                "Registraci této Mapy ověřte v protokolu Worldu.",
            PolicyReason.DependencyUnknown => "Chybí údaje pro ověření povinné podmínky.",
            PolicyReason.None when Advice.Recommendation == Recommendation.WouldStart => "Služba je připravená. Před ručním spuštěním ověřte stav AutoStartu.",
            PolicyReason.None => "Služba odpovídá a její povinné vazby jsou v pořádku.",
            _ => frame.Source != MonitoringSource.Live ? "Čekáme na aktuální snímek." :
                "Chybí vyhodnocení pro tento snímek. Aktualizujte Orchestrator."
        };
        Dependencies = Advice?.Checks is not { Length: > 0 } checks ? "—" :
            string.Join(", ", checks.Select(x => x.TargetId).Distinct().Select(id =>
                frame.Services.GetValueOrDefault(id)?.Name ?? $"#{id}"));
    }
}

public sealed partial class ServicesViewModel
{
    [ObservableProperty] private bool topology;
    [ObservableProperty] private string policySummary = "", impact = "", offlineLabel = "", timeoutLabel = "";
    [ObservableProperty] private ConditionRow[] conditions = [];
    [ObservableProperty] private string worldConnections = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OverviewTab)), NotifyPropertyChangedFor(nameof(PolicyTab)),
        NotifyPropertyChangedFor(nameof(PerformanceTab)), NotifyPropertyChangedFor(nameof(TimelineTab))]
    private string detailTab = "overview";
    public bool OverviewTab => DetailTab == "overview";
    public bool PolicyTab => DetailTab == "policy";
    public bool PerformanceTab => DetailTab == "performance";
    [ObservableProperty] private int periodIndex;
    public string[] Periods { get; } = ["5 minut", "15 minut", "60 minut"];
    [ObservableProperty] private ChartSeries? usersSeries, sessionsSeries, pingSeries;
    [ObservableProperty] private string hostMetrics = "", measurements = "";

    [RelayCommand] private void View(string mode) => Topology = mode == "topology";
    [RelayCommand] private void Tab(string name) => DetailTab = name;
    [RelayCommand] private void Jump(uint id)
    {
        if (_frame != null) Inspect(id, _frame.Cursor.ServerEpoch);
    }
    [RelayCommand] private void QuickFilter(string state)
    {
        var previous = State;
        ShowAll();
        State = previous == state ? AllStates : state;
    }

    partial void OnTopologyChanged(bool value)
    {
        foreach (var row in _all) row.Topology = value;
        DetailTab = value ? "policy" : "overview";
        Filter();
    }

    partial void OnPeriodIndexChanged(int value) => UpdateDiagnostics();
    partial void OnDetailTabChanged(string value) => UpdateDiagnostics();

    private void UpdateDiagnostics()
    {
        if (_frame is not { } frame || Selected is not { } selected || !frame.Services.TryGetValue(selected.Id, out var service))
        {
            Conditions = [];
            Registrations = [];
            PolicyExplanation = RegistrationTitle = "";
            WorldConnections = Impact = HostMetrics = Measurements = "";
            UsersSeries = SessionsSeries = PingSeries = null;
            return;
        }
        if (PolicyTab)
        {
            var registrations = RegistrationRows(frame, service).ToArray();
            if (!Registrations.SequenceEqual(registrations)) Registrations = registrations;
            RegistrationTitle = service.TypeId == Proto.SVRGRP_MAPSVR
                ? $"REGISTRACE MAPY #{service.InstanceId}" : "REGISTRACE MAP";
            PolicyExplanation = Summarize(registrations, selected);
            WorldConnections = DescribeWorldConnections(frame, service);
            var related = new List<(uint Id, string Text, bool Warning)>();
            foreach (var check in selected.Advice?.Checks ?? [])
                related.Add((check.TargetId, Describe(check), check.State is not (CheckState.Satisfied or CheckState.Informational)));
            foreach (var other in _all)
                foreach (var check in other.Advice?.Checks ?? [])
                    if (check.TargetId == selected.Id && check.Kind != DependencyKind.ConflictsWith)
                        related.Add((other.Id, ImpactOnOther(check.Kind), false));
            var rows = related.GroupBy(x => x.Id).Select(group => new ConditionRow(group.Key,
                frame.Services.GetValueOrDefault(group.Key)?.Name ?? $"Služba #{group.Key}",
                string.Join("\n", group.Select(x => x.Text).Distinct()), group.Any(x => x.Warning),
                frame.Services.ContainsKey(group.Key))).OrderByDescending(x => x.Warning).ToArray();
            if (!Conditions.SequenceEqual(rows)) Conditions = rows;
            Impact = service.TypeId == Proto.SVRGRP_WORLDSVR && ServiceBinding.Resolve(service).Driver == ServiceDriver.Local && Live
                ? $"Zastavení Worldu vypne restart spravovaných členů skupiny. Počet členů včetně Worldu: {frame.Services.Values.Count(x => x.GroupId == service.GroupId && ServiceBinding.Resolve(x).Driver == ServiceDriver.Local)}. Přesný dopad určí náhled."
                : "";
        }
        if (!PerformanceTab && !OverviewTab) return;

        var minutes = PeriodIndex switch { 1 => 15, 2 => 60, _ => 5 };
        var end = Live ? frame.ServerNow : frame.CapturedAt;
        var start = end.AddMinutes(-minutes);
        ChartPeriod = Periods[PeriodIndex is >= 0 and <= 2 ? PeriodIndex : 0];
        ChartStart = start.ToLocalTime().ToString("HH:mm");
        ChartEnd = end.ToLocalTime().ToString("HH:mm");
        var points = selected.Metrics.Since(start).ToArray();
        ChartSeries Series(Func<MetricPoint, uint> read) =>
            new(points.Select(p => new ChartPoint((p.At - start).TotalMinutes / minutes, read(p), p.Gap)).ToArray());
        UsersSeries = service.Activity switch
        {
            ServiceActivity.Connections => Series(x => x.Sessions),
            ServiceActivity.LogEvents => new(points.Where(p => p.Accepted.HasValue).Select(p => new ChartPoint(
                (p.At - start).TotalMinutes / minutes, (uint)Math.Clamp(p.Accepted!.Value, 0, uint.MaxValue), p.Gap)).ToArray()),
            _ => Series(x => x.Users)
        };
        SessionsSeries = Series(x => x.Sessions);
        PingSeries = Series(x => x.Ping);
        HostMetrics = Live && service.LocalMetrics && frame.MachineSamples.TryGetValue(service.MachineId, out var host)
            && host.ReceivedAt <= end && end - host.ReceivedAt < TimeSpan.FromSeconds(5)
            ? $"CPU {host.Cpu} %    RAM {host.Memory} %    Síť {host.Network:0.#} %" : "Měření hostitele není dostupné.";
        string Time(DateTimeOffset? at) => at?.ToLocalTime().ToString("d. M. HH:mm:ss") ?? "—";
        var sample = selected.Last;
        var connected = Live && service.LinkState == "Connected" && service.ConnectedAtUtc is { } since && end >= since
            ? (end - since).ToString(@"d\.hh\:mm\:ss") : "—";
        if (!selected.ShowPlayers)
        {
            Measurements = $"Délka spojení   {connected}\n{selected.ActivityTitle}   {selected.ActivityValue}\n" +
                $"{selected.SecondaryTitle}   {selected.SecondaryValue}\nPoslední zastavení   {Time(sample?.LastStopAt)}";
            return;
        }
        Measurements = $"Délka spojení   {connected}\nAktivní hráči   {(selected.Good ? sample?.ActiveUsers.ToString() : "—")}\n" +
            $"Čas maxima   {Time(sample?.PeakAt)}\nPoslední zastavení   {Time(sample?.LastStopAt)}";
    }

    // Legacy World reports only WorldState.Servers.Count.
    // This is context for an operator, never evidence for a RequiresRegistration check.
    private static string DescribeWorldConnections(MonitoringFrame frame, Service selected)
    {
        if (selected.TypeId is not (Proto.SVRGRP_MAPSVR or Proto.SVRGRP_WORLDSVR) ||
            frame.Source != MonitoringSource.Live) return "";
        var worlds = frame.Services.Values.Where(s => s.TypeId == Proto.SVRGRP_WORLDSVR &&
            s.GroupId == selected.GroupId && (selected.TypeId == Proto.SVRGRP_MAPSVR || s.Id == selected.Id))
            .OrderBy(s => s.Id);
        var lines = new List<string>();
        foreach (var world in worlds)
        {
            if (frame.Samples.GetValueOrDefault(world.Id) is { RegisteredMaps: { } registered } current)
            {
                if (selected.TypeId == Proto.SVRGRP_WORLDSVR && !frame.Services.Values.Any(s =>
                    s.GroupId == world.GroupId && s.TypeId == Proto.SVRGRP_MAPSVR))
                {
                    if (!WorldRegistration.IsCurrent(world, current, frame.ServerNow)) return "Čekáme na aktuální měření registrací.";
                    if (registered.Length == 0) return "World neeviduje žádnou Mapu.";
                }
                continue;
            }
            if (ServiceHealthEvaluator.Evaluate(frame, world).Response != ServiceResponse.Healthy ||
                !frame.Samples.TryGetValue(world.Id, out var sample) ||
                selected.ConnectedAtUtc > sample.ReceivedAt)
            {
                lines.Add($"{world.Name}   ·   Čekáme na aktuální měření.");
                continue;
            }
            lines.Add($"{world.Name}   ·   Registrovaná spojení: {sample.Sessions}   ·   {sample.ReceivedAt.ToLocalTime():HH:mm:ss}");
        }
        if (lines.Count == 0) return worlds.Any() ? "" : "V přehledu této skupiny chybí World. Registraci Mapy nelze ověřit.";
        lines.Add("Samotný počet spojení nepotvrzuje registraci konkrétní Mapy.");
        return string.Join("\n", lines);
    }

    private static string ImpactOnOther(DependencyKind kind) => kind switch
    {
        DependencyKind.WorldRestart => "Zastavení Worldu vypne automatický restart této služby.",
        DependencyKind.RequiresHealthy => "Pro svůj provoz potřebuje odezvu této služby.",
        DependencyKind.Wants => "Bez této služby může běžet s omezením.",
        DependencyKind.RequiresRegistration => "Vyžaduje registraci u této služby.",
        DependencyKind.StopWith => "Má se odstavit společně s touto službou.",
        DependencyKind.After => "Má se spustit po této službě.",
        _ => "Ke svému běhu potřebuje tuto službu."
    };

    private static string Describe(DependencyCheck check)
    {
        if (check.State == CheckState.Missing) return "Služba uvedená v pravidlech chybí v přehledu.";
        if (check.State == CheckState.Cycle) return "Obě služby na sebe při spuštění čekají.";
        if (check.State == CheckState.Unknown) return check.Kind == DependencyKind.RequiresRegistration
            ? "Registraci Mapy nelze ověřit." : "Chybí údaje pro ověření této vazby.";
        bool ok = check.State == CheckState.Satisfied;
        return check.Kind switch
        {
            DependencyKind.Requires => ok ? "Požadovaná služba běží." : "Požadovaná služba není připravená.",
            DependencyKind.Wants => ok ? "Volitelná služba je dostupná." : "Volitelná služba není dostupná.",
            DependencyKind.After => "Tato služba se má spustit jako první.",
            DependencyKind.ConflictsWith => ok ? "Druhá služba je zastavená." : "Tyto služby nemají běžet současně.",
            DependencyKind.RequiresHealthy => ok ? "Služba odpovídá." : "Služba nebo její závislosti nejsou připravené.",
            DependencyKind.RequiresRegistration => ok ? "Registrace je potvrzená." : "Registrace chybí.",
            DependencyKind.StopWith => "Obě služby mají společnou odstávku.",
            DependencyKind.WorldRestart => ok ? "Automatický restart Worldu je povolený." : "Automatický restart Worldu je vypnutý.",
            _ => "Tuto vazbu nelze vyhodnotit."
        };
    }
}
