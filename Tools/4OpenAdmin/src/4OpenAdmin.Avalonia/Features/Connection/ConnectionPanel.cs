using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;

namespace FourOpen.Admin.Desktop;

public sealed record LinkRow(string Time, string Description);

public sealed partial class ConnectionPanel : ObservableObject
{
    private IConnectionDiagnostics? _source;
    private ConnectionReport? _report;
    [ObservableProperty] private string status = "", details = "", age = "", token = "", expires = "", cause = "";
    [ObservableProperty] private string current = "", average = "", unavailable = "", count = "", range = "", exportResult = "";
    [ObservableProperty] private IBrush color = Brush.Parse("#70D8BC");
    [ObservableProperty] private bool retryVisible, canRetry, canExport;
    [ObservableProperty] private ChartSeries series = new([]);
    [ObservableProperty] private LinkRow[] rows = [];

    [RelayCommand] private void Retry() => _source?.RetryNow();

    internal void Update(MonitoringFrame frame, IConnectionDiagnostics? source, bool visible)
    {
        _source = source;
        var report = _report = source?.ReadConnection();
        CanExport = report != null;
        bool offline = frame.Source == MonitoringSource.Offline;
        var attempt = report?.Attempt ?? 0;
        var now = report?.At ?? DateTimeOffset.UtcNow;
        var state = frame.Source switch
        {
            MonitoringSource.Live => ("Připojeno", "#70D8BC"),
            MonitoringSource.Offline when report?.NetworkAvailable == false => ("Síť nedostupná", "#A7BBCF"),
            MonitoringSource.Offline when attempt >= 4 => ("Server nedostupný", "#FF978B"),
            MonitoringSource.Offline => ("Obnovuji spojení", "#FFAE64"),
            MonitoringSource.Delayed => ("Opožděná data", "#FFC17A"),
            _ => ("Synchronizace", "#F8D678")
        };
        if (Status != state.Item1)
        {
            Status = state.Item1;
            Color = Brush.Parse(state.Item2);
        }
        var latency = report?.Latencies.LastOrDefault();
        Current = !offline && latency is { } sample && sample.At >= report!.ConnectedSince &&
            now - sample.At < TimeSpan.FromSeconds(20) ? $"{sample.Milliseconds:0.#} ms" : "—";
        var delay = report?.NextAttempt is { } retry ? Math.Max(0, (int)Math.Ceiling((retry - now).TotalSeconds)) : 0;
        RetryVisible = offline && source != null;
        CanRetry = RetryVisible && delay > 0;
        Details = report == null ? "" : offline
            ? $"Výpadek {Duration(report.Outage)}"
            : $"{Current}  ·  {Duration(now - report.ConnectedSince)}";
        var seconds = Math.Max(0, (long)(frame.ServerNow - frame.CapturedAt).TotalSeconds);
        Age = offline ? delay > 0 ? $"Pokus {attempt+1} za {delay} s" : $"Pokus {Math.Max(1, attempt)}"
            : seconds < 60 ? $"Data před {seconds} s" : $"Data před {seconds / 60} min";
        if (!visible || report == null) return;
        Count = report.Interruptions.ToString();
        Unavailable = Duration(report.TotalOutage);
        Cause = report.LastFailure is { } last ? $"Poslední výpadek  ·  {Label(last)}" : "Bez výpadků od přihlášení";
        Token = report.Token switch
        {
            TokenStatus.Valid => "Platný",
            TokenStatus.Refreshing => "Probíhá obnova",
            TokenStatus.Waiting => "Čeká na obnovu",
            TokenStatus.Rejected => "Obnova odmítnuta",
            _ => "Spravuje přihlášení"
        };
        Expires = report.Expires is { } expiration ? $"Platnost do {expiration.ToLocalTime():HH:mm:ss}" : "";
        var samples = report.Latencies;
        Average = samples.Length == 0 ? "—" : $"{samples.Average(p => p.Milliseconds):0.#} ms";
        Series = new(samples.Select(p => new ChartPoint(1 - (now - p.At).TotalMinutes / 30,
            (uint)Math.Round(p.Milliseconds), p.Gap)).ToArray());
        Range = samples.Length == 0 ? "Čekám na měření" : $"{Series.Range} ms";
        var rows = report.Events.Reverse().Select(e => new LinkRow(e.At.ToLocalTime().ToString("HH:mm:ss"),
            e.Kind == LinkEvent.Retrying ? $"Pokus o připojení č. {e.Attempt}" : Label(e.Kind))).ToArray();
        if (!Rows.SequenceEqual(rows)) Rows = rows;
    }

    private static string Duration(TimeSpan elapsed) =>
        $"{Math.Max(0, (long)elapsed.TotalHours):00}:{elapsed:mm\\:ss}";

    private static string Label(LinkEvent kind) => kind switch
    {
        LinkEvent.Connected => "Spojení navázáno",
        LinkEvent.NetworkDown => "Síť není dostupná",
        LinkEvent.NetworkChanged => "Změna sítě",
        LinkEvent.Wake => "Kontrola po návratu z nečinnosti",
        LinkEvent.NoResponse => "Orchestrator neodpovídá na kontrolní dotazy",
        LinkEvent.SocketClosed => "Přerušený WebSocket",
        LinkEvent.TransportFailure => "Chyba při přenosu dat",
        LinkEvent.Restored => "Spojení obnoveno",
        LinkEvent.Manual => "Ruční pokus o připojení",
        LinkEvent.Renewed => "Přístupový token obnoven",
        LinkEvent.RenewalFailed => "Obnova tokenu se nezdařila",
        LinkEvent.Rotated => "Spojení používá nový token",
        _ => "Přerušení spojení s Orchestratorem"
    };

    internal string? Export() => _report == null ? null : JsonSerializer.Serialize(_report,
        new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } });
}
