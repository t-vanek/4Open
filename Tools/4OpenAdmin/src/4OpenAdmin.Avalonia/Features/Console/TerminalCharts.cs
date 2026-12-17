using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

// Keep observations in their original time buckets. Missing measurements are never zeroes.
internal static class TerminalCharts
{
    internal static string Duration(TimeSpan span) => span.TotalMinutes == 60 ? "1h" : $"{span.TotalMinutes:0}m";

    internal static MonitorLine Series<T>(string label, IEnumerable<T> samples, DateTimeOffset now, TimeSpan span,
        Func<T, DateTimeOffset> time, Func<T, double?> value, string unit = "")
    {
        const int width = 32;
        const string bars = "▁▂▃▄▅▆▇█";
        var buckets = new double[width];
        var counts = new int[width];
        double sum = 0, max = 0;
        int count = 0;
        var start = now - span;
        foreach (var sample in samples)
        {
            var elapsed = time(sample) - start;
            if (elapsed < TimeSpan.Zero || elapsed > span || value(sample) is not double v || !double.IsFinite(v) || v < 0)
                continue;
            var index = Math.Min(width - 1, (int)(elapsed.TotalSeconds * width / span.TotalSeconds));
            buckets[index] += v;
            counts[index]++;
            max = Math.Max(max, v);
            sum += v;
            count++;
        }
        if (count == 0) return new($"{label,-11} No measurements", "NOTE");
        var graph = new char[width];
        for (int i = 0; i < width; i++)
            graph[i] = counts[i] == 0 ? ' ' :
                bars[max == 0 ? 0 : (int)Math.Round(buckets[i] / counts[i] / max * (bars.Length - 1))];
        return new($"{label,-11}│{new string(graph)}│  avg {sum / count:0.#}{unit}  max {max:0.#}{unit}");
    }

    internal static IEnumerable<MonitorLine> Service(ServiceRowViewModel row, DateTimeOffset now, TimeSpan span)
    {
        var samples = row.Metrics.Since(now - span).Where(p => p.At <= now).ToArray();
        var count = samples.Length == 1 ? "1 sample" : $"{samples.Length} samples";
        yield return new($"LAST {Duration(span)}  ·  {count}  ·  blank = no data", "NOTE");
        yield return Series("Latency", samples, now, span, p => p.At, p => p.Ping, " ms");
        if (row.ShowPlayers) yield return Series("Players", samples, now, span, p => p.At, p => p.Users);
        if (!row.IsLog) yield return Series("Sessions", samples, now, span, p => p.At, p => p.Sessions);
        else yield return Series("Accepted", samples, now, span, p => p.At, p => p.Accepted);
    }
}

internal sealed class TerminalSystemHistory
{
    private readonly Queue<InfrastructureSample> _samples = new();
    private DateTimeOffset? _last;
    private Guid? _node;

    internal void Clear()
    {
        _samples.Clear();
        _last = null;
        _node = null;
    }

    internal void Observe(Guid node, InfrastructureSample sample)
    {
        if (_node != node) Clear();
        _node = node;
        if (_last >= sample.MeasuredAtUtc) return;
        _last = sample.MeasuredAtUtc;
        while (_samples.TryPeek(out var oldest) &&
            (sample.MeasuredAtUtc - oldest.MeasuredAtUtc > TimeSpan.FromHours(1) || _samples.Count >= 1801))
            _samples.Dequeue();
        _samples.Enqueue(sample);
    }

    internal IEnumerable<MonitorLine> Lines(DateTimeOffset now, TimeSpan span)
    {
        static double? Load(long? total, long? free) => total is > 0 && free is >= 0 && free <= total
            ? 100d * (total - free) / total : null;
        MonitorLine Chart(string name, Func<InfrastructureSample, double?> metric, string unit = "%") =>
            TerminalCharts.Series(name, _samples, now, span, p => p.MeasuredAtUtc, metric, unit);
        yield return new($"SYSTEM HISTORY  ·  {TerminalCharts.Duration(span)}  ·  blank = no data", "NOTE");
        yield return Chart("CPU", p => p.CpuPercent);
        yield return Chart("Memory", p => Load(p.TotalMemoryBytes, p.AvailableMemoryBytes));
        yield return Chart("Volume", p => Load(p.VolumeBytes, p.FreeVolumeBytes));
        yield return Chart("RX", p => p.ReceiveBytesPerSecond / 1024d, " KiB/s");
        yield return Chart("TX", p => p.SendBytesPerSecond / 1024d, " KiB/s");
    }
}
