using CommunityToolkit.Mvvm.ComponentModel;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using FourOpen.Orchestrator.Protocol;
using Sample = FourOpen.Orchestrator.Contracts.V2.ServiceSample;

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
    internal ServiceTarget Target { get; private set; }
    public string DisplayTitle => IsWorld ? "Herní svět" : IsMap ? $"Mapová služba {Target.Number}" :
        IsLogin ? "Přihlášení" : IsPatch ? "Aktualizace" : IsLog ? "Herní záznamy" : Name;
    internal byte GroupId { get; private set; }
    [ObservableProperty] private string restart = "", restartHeading = "Automatický restart";
    [ObservableProperty] private string? agentSummary;
    [ObservableProperty] private bool isMap, isRelay, isWorld, disconnected, isLogin, isPatch, isLog, showPlayers;
    [ObservableProperty] private string activityTitle = "", activityValue = "", secondaryTitle = "", secondaryValue = "", chartTitle = "";
    internal string? Traffic { get; private set; }

    internal static string ActivityText(ServiceActivity activity, Sample? sample) => activity switch
    {
        ServiceActivity.Connections => sample?.Sessions.ToString() ?? "—",
        ServiceActivity.LogEvents => sample?.Log?.Accepted.ToString() ?? "—",
        _ => sample?.Users.ToString() ?? "—"
    };
    internal bool Unverified => !Problem && Health.Response != ServiceResponse.Healthy;
    public bool Problem => Health.IsProblem;
    internal ServiceHealth Health { get; private set; }
    internal long? ReplyAgeTicks { get; private set; }
    internal Sample? Last { get; private set; }

    internal void Update(MonitoringFrame frame, Service service, IReadOnlyList<string>? permissions = null)
    {
        var oldTitle = DisplayTitle;
        Target = ServiceTarget.From(service);
        Name = service.Name;
        GroupId = service.GroupId;
        Group = service.GroupId == 0 ? "Globální služby" :
            $"{service.GroupId} · {frame.Groups.GetValueOrDefault(service.GroupId, "—")}";
        Type = frame.Types.GetValueOrDefault(service.TypeId, service.TypeId.ToString());
        var iconType = Type.ToUpperInvariant() switch
        {
            "MAP" => Proto.SVRGRP_MAPSVR,
            "RELAY" => Proto.SVRGRP_RLYSVR,
            "WORLD" => Proto.SVRGRP_WORLDSVR,
            _ => service.TypeId
        };
        IsLogin = service.Activity == ServiceActivity.Connections && service.TypeId == Proto.SVRGRP_LOGINSVR;
        IsPatch = service.Activity == ServiceActivity.Connections && service.TypeId == Proto.SVRGRP_PATCHSVR;
        IsLog = service.Activity == ServiceActivity.LogEvents;
        ShowPlayers = service.Activity == ServiceActivity.Players;
        if (IsLogin || IsPatch || IsLog)
        {
            Type = IsLogin ? "Login" : IsPatch ? "Patch" : "TLog";
            if (service.Name is "TLOGIN_GSP" or "TPATCH_GSP" or "TLOG_GSP") Name = Type;
        }
        IsMap = iconType == Proto.SVRGRP_MAPSVR;
        IsRelay = iconType == Proto.SVRGRP_RLYSVR;
        IsWorld = iconType == Proto.SVRGRP_WORLDSVR;
        if (oldTitle != DisplayTitle) OnPropertyChanged(nameof(DisplayTitle));
        RestartHeading = service.Automation == null ? "Automatický restart" : "Automatická obnova";
        Restart = service.Automation is { } rule ? AutomationText.State(rule) :
            ServiceBinding.Resolve(service).Driver is ServiceDriver.Docker or ServiceDriver.Agent ? "Řídí Docker" :
            (service.RestartEnabled switch { true => "Povolen", false => "Zakázán", _ => "Neznámý" })
            + (service.RestartPersisted == false ? " · neuložen" : "");
        Machine = string.IsNullOrWhiteSpace(service.HostLabel)
            ? frame.Machines.GetValueOrDefault(service.MachineId, service.MachineId.ToString()) : service.HostLabel;
        AgentSummary = frame.AgentFor(service) is { } agent ? DescribeAgent(agent, frame.ServerNow) : null;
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
            "Connected" => "Připojeno", "Disconnected" => "Odpojeno", "NotConfigured" => "CT nenastaveno", _ => "Neověřeno"
        };
        Disconnected = health.Response == ServiceResponse.Disconnected;
        Status = health.Response switch
        {
            ServiceResponse.Healthy => "V pořádku", ServiceResponse.Disconnected => "Odpojeno",
            ServiceResponse.Timeout => "Bez odezvy", ServiceResponse.Waiting => "Čekání",
            ServiceResponse.Unverified when service.LinkState == "NotConfigured" => Process,
            ServiceResponse.Unverified => "Neověřeno", _ => "Bez dat"
        };
        if (service.Automation?.Maintenance == true && frame.AgentFor(service)?.Link == AgentLink.Live &&
            (health.Process == ServiceStatus.Stopped && service.LinkState != "Connected" ||
             health.Process == ServiceStatus.Running && health.Response is not (ServiceResponse.Timeout or ServiceResponse.Disconnected)))
            Status = "Údržba";
        Health = health;
        UpdatePolicy(frame);
        Metrics.Observe(frame, service, health);
        bool live = frame.Source == MonitoringSource.Live;
        Good = live && !Problem && health.Response == ServiceResponse.Healthy;
        UpdateIssues(frame, service, permissions);
        Warning = live && (HasIssue || Problem);
        frame.Samples.TryGetValue(Id, out var sample);
        if (sample != null) Last = sample;
        ReplyAgeTicks = Last != null && (!live || frame.ServerNow - Last.ReceivedAt >= TimeSpan.FromSeconds(-1))
            ? (frame.ServerNow - Last.ReceivedAt).Ticks : null;
        Reply = Last == null ? "—" : live ? Age(frame.ServerNow - Last.ReceivedAt) :
            Time(Last.ReceivedAt, frame.ServerNow);
        Players = Good && ShowPlayers ? sample!.Users.ToString() : "—";
        ActivityTitle = IsLog ? "Přijato" : ShowPlayers ? "Hráči" : "Spojení";
        ChartTitle = IsLog ? "Přijaté zprávy" : ShowPlayers ? "Vývoj počtu hráčů" : "Klientská spojení";
        ActivityValue = ActivityText(service.Activity, Good ? sample : null);
        SecondaryTitle = IsLog ? "Odmítnuto" : ShowPlayers ? "Maximum" : "Odpověď";
        SecondaryValue = IsLog ? (Good ? sample?.Log?.Rejected.ToString() : null) ?? "—" :
            ShowPlayers ? Last?.PeakUsers.ToString() ?? "—" : Reply;
        Traffic = !Good || ShowPlayers ? null : IsLog
            ? $"Přijato {ActivityValue} · odmítnuto {SecondaryValue}"
            : $"{(IsLogin ? "Přihlášení" : "Aktualizace")} · spojení {ActivityValue}";
        Present(frame, service);
        UpdateNavigator(frame, service);
        Ping = Good ? $"{sample!.PingMs} ms" : "—";
    }

    private static string DescribeAgent(AgentObservation agent, DateTimeOffset now)
    {
        var label = agent.Link switch
        {
            AgentLink.Live => "Agent připojen",
            AgentLink.Synchronizing => "Agent se připojuje",
            AgentLink.Delayed => "Opožděné údaje agenta",
            AgentLink.Offline => "Agent odpojen",
            AgentLink.Revoked => "Agent bez schválení",
            _ => "Stav agenta neověřen"
        };
        return agent.LastReportUtc is { } at ? $"{label} · hlášení {Age(now - at)}" : label;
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
                ServiceResponse.Disconnected => "Orchestrator nemá spojení s touto službou.",
                ServiceResponse.Waiting => "Čekáme na první odpověď z nového spojení.",
                ServiceResponse.Unverified => "Server nepotvrdil původ měření. Údaje jsou pouze orientační.",
                ServiceResponse.Healthy => "Služba odpovídá na kontrolní dotazy.",
                _ => "Chybí čas poslední odpovědi a začátku spojení."
            };
        return new($"{row.Group}   /   {row.Machine}   /   #{row.Id}",
            row.Issue?.Next ?? reason,
            last == null ? "—" : ServiceRowViewModel.Time(last.ReceivedAt, frame.ServerNow),
            ServiceRowViewModel.ActivityText(frame.Services[row.Id].Activity, last), last == null ? "—" : $"{last.PingMs} ms",
            last?.PeakUsers.ToString() ?? "—", last?.StopCount.ToString() ?? "—");
    }
}
