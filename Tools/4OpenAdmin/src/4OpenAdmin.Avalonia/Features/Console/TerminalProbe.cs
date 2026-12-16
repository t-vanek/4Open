using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

internal sealed record TerminalProbe(Guid? Id, string Kind, string Message, DateTimeOffset? Measured = null)
{
    internal static TerminalProbe From(AgentProbeItem item) => item.Status switch
    {
        "Queued" or "Issued" => new(item.OperationId, "PROBE_WAIT", "Waiting for agent."),
        "Observed" when item.Observation == "Running" => new(item.OperationId, "PROBE_OK", "Process running.", item.FinishedUtc),
        "Observed" when item.Observation == "Stopped" => new(item.OperationId, "PROBE_STOPPED", "Process stopped.", item.FinishedUtc),
        _ => new(item.OperationId, "PROBE_ERROR", $"No confirmed measurement · {item.Status}", item.FinishedUtc)
    };
}

public sealed partial class OperationsConsole
{
    internal void RecordProbe(TerminalProbe probe)
    {
        if (probe.Id == null) { Answer(probe.Message, "ERROR"); return; }
        var patch = Services.FirstOrDefault(s => s.Row.IsPatch);
        if (patch == null) return;
        if (probe.Kind == "PROBE" && HasFilter) ResetFilter();
        var at = probe.Measured ?? _time;
        if (probe.Kind == "PROBE_STOPPED" && (patch.ProcessMeasured == null || patch.ProcessMeasured <= at))
            patch.StoppedAt = at;
        else if (probe.Kind == "PROBE_OK" && patch.StoppedAt < at) patch.StoppedAt = null;
        UpdateWarnings();
        Write(probe.Kind, probe.Message, patch.Target.Id, probe.Kind is "PROBE_ERROR" or "PROBE_STOPPED", probe.Measured, probe.Id);
        UpdateCount();
    }

    internal IEnumerable<HistoryRow> Probes()
    {
        foreach (var e in _lines.Where(e => e.OperationId != null && e.Kind.StartsWith("PROBE", StringComparison.Ordinal))
            .Reverse().DistinctBy(e => e.OperationId))
        {
            var pending = e.Kind is "PROBE" or "PROBE_WAIT";
            var status = e.Kind switch
            {
                "PROBE_STOPPED" => "Stopped", "PROBE_ERROR" => "Failed", "PROBE_OK" => "Running", _ => "Pending"
            };
            yield return new(e.OperationId!.Value, status, e.Message, pending)
                { TerminalAction = "check", TerminalDetail = e.Message, TargetId = e.ServiceId };
        }
    }

    internal long OrderOf(Guid operation) => _lines.FindIndex(e => e.OperationId == operation);
}
