using CommunityToolkit.Mvvm.ComponentModel;
using FourOpen.Admin.Client;
using FourOpen.Control.Contracts.V2;
using TControl.Protocol;
using Sample = FourOpen.Control.Contracts.V2.ServiceSample;

namespace FourOpen.Admin.Desktop;

public sealed partial class ServiceRowViewModel(uint id) : ObservableObject
{
    public uint Id { get; } = id;
    [ObservableProperty] private string name = "", group = "", type = "", machine = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VisibleStatus)), NotifyPropertyChangedFor(nameof(DetailTitle))]
    private string status = "";
    [ObservableProperty] private string process = "", link = "", reply = "", players = "", ping = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Normal)), NotifyPropertyChangedFor(nameof(VisibleStatus))] private bool good;
    [ObservableProperty] private bool warning;
    [ObservableProperty] private string? section;
    internal byte GroupId { get; private set; }
    [ObservableProperty] private string restart = "";
    [ObservableProperty] private bool isMap, isRelay, isWorld, disconnected;
    internal bool Unverified => !Problem && Health.Response != ServiceResponse.Healthy;
    public bool Problem => Health.IsProblem;
    internal ServiceHealth Health { get; private set; }
    internal long? ReplyAgeTicks { get; private set; }
    internal Sample? Last { get; private set; }

    internal void Update(MonitoringFrame frame, Service service, IReadOnlyList<string>? permissions = null)
    {
        Name = service.Name;
        GroupId = service.GroupId;
        Group = $"{service.GroupId} · {frame.Groups.GetValueOrDefault(service.GroupId, "—")}";
        Type = frame.Types.GetValueOrDefault(service.TypeId, service.TypeId.ToString());
        var iconType = Type.ToUpperInvariant() switch
        {
            "MAP" => Proto.SVRGRP_MAPSVR,
            "RELAY" => Proto.SVRGRP_RLYSVR,
            "WORLD" => Proto.SVRGRP_WORLDSVR,
            _ => service.TypeId
        };
        IsMap = iconType == Proto.SVRGRP_MAPSVR;
        IsRelay = iconType == Proto.SVRGRP_RLYSVR;
        IsWorld = iconType == Proto.SVRGRP_WORLDSVR;
        Restart = service.ControlMode == "Docker" ? "Řídí Docker" :
            (service.RestartEnabled switch { true => "Povolen", false => "Zakázán", _ => "Neznámý" })
            + (service.RestartPersisted == false ? " · neuložen" : "");
        Machine = string.IsNullOrWhiteSpace(service.HostLabel)
            ? frame.Machines.GetValueOrDefault(service.MachineId, service.MachineId.ToString()) : service.HostLabel;
        var health = ServiceHealthEvaluator.Evaluate(frame, service);
        Process = health.Process switch
        {
            ServiceStatus.Running => "Běží", ServiceStatus.Stopped => "Zastaveno",
            ServiceStatus.Starting => "Spouští se", ServiceStatus.Stopping => "Zastavuje se",
            ServiceStatus.Paused => "Pozastaveno", ServiceStatus.Pausing => "Pozastavuje se",
            ServiceStatus.Resuming => "Obnovuje se", _ => "Neověřeno"
        };
        Link = service.LinkState switch
        {
            "Connected" => "Připojeno", "Disconnected" => "Odpojeno", _ => "Neověřeno"
        };
        Disconnected = health.Response == ServiceResponse.Disconnected;
        Status = health.Response switch
        {
            ServiceResponse.Healthy => "V pořádku", ServiceResponse.Disconnected => "Odpojeno",
            ServiceResponse.Timeout => "Bez odezvy", ServiceResponse.Waiting => "Čekání",
            ServiceResponse.Unverified => "Neověřeno", _ => "Bez dat"
        };
        Health = health;
        UpdatePolicy(frame);
        Metrics.Observe(frame, service, health);
        bool live = frame.Source == MonitoringSource.Live;
        Good = live && !Problem && health.Response == ServiceResponse.Healthy;
        var counts = ComparePlayers(frame, service);
        Issue = ServiceIssue.Find(frame, service, health, Advice, permissions) ?? counts;
        Present(frame, service);
        Warning = live && (HasIssue || Problem);
        frame.Samples.TryGetValue(Id, out var sample);
        if (sample != null) Last = sample;
        ReplyAgeTicks = Last != null && (!live || frame.ServerNow - Last.ReceivedAt >= TimeSpan.FromSeconds(-1))
            ? (frame.ServerNow - Last.ReceivedAt).Ticks : null;
        Reply = Last == null ? "—" : live ? Age(frame.ServerNow - Last.ReceivedAt) :
            Time(Last.ReceivedAt, frame.ServerNow);
        Players = Good ? sample!.Users.ToString() : "—";
        Ping = Good ? $"{sample!.PingMs} ms" : "—";
    }

    internal static string Time(DateTimeOffset t, DateTimeOffset now) =>
        t.ToLocalTime().ToString(t.LocalDateTime.Date == now.LocalDateTime.Date ? "HH:mm:ss" : "d.M. HH:mm");

    internal static string Age(TimeSpan age) => age.TotalSeconds switch
    {
        < -1 => "Neověřeno",
        < 1 => "právě teď",
        < 60 => $"před {(int)age.TotalSeconds} s",
        < 3600 => $"před {(int)age.TotalMinutes} min",
        < 86400 => $"před {(int)age.TotalHours} h",
        _ => $"před {(int)age.TotalDays} d"
    };
}

public sealed record ServiceDetailViewModel(string Identity, string Reason, string Received,
    string Players, string Ping, string Peak, string Stops)
{
    internal static ServiceDetailViewModel From(ServiceRowViewModel row, MonitoringFrame frame)
    {
        var last = row.Last;
        var reason = frame.Source != MonitoringSource.Live ? "Aktuální stav služby nelze ověřit." :
            row.Health.Process == ServiceStatus.Stopped ? "Proces je zastavený. Ověřte, zda jde o plánovanou odstávku." :
            row.Health.Response switch
            {
                ServiceResponse.Timeout => "Spojení trvá, ale služba déle než 60 s neodpověděla.",
                ServiceResponse.Disconnected => "TControl nemá spojení s touto službou.",
                ServiceResponse.Waiting => "Čekáme na první odpověď z nového spojení.",
                ServiceResponse.Unverified => "Server nepotvrdil původ měření. Údaje jsou pouze orientační.",
                ServiceResponse.Healthy => "Služba odpovídá na kontrolní dotazy.",
                _ => "Chybí čas poslední odpovědi a začátku spojení."
            };
        return new($"{row.Group}   /   {row.Machine}   /   #{row.Id}",
            row.Issue?.Next ?? reason,
            last == null ? "—" : ServiceRowViewModel.Time(last.ReceivedAt, frame.ServerNow),
            last?.Users.ToString() ?? "—", last == null ? "—" : $"{last.PingMs} ms",
            last?.PeakUsers.ToString() ?? "—", last?.StopCount.ToString() ?? "—");
    }
}
