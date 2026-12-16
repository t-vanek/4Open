using System.Text.Json.Serialization;

namespace FourOpen.Admin.Desktop;

// Keep the observed service separate from the target of an operation (e.g. Map vs World).
public sealed record ConsoleEvent(long Sequence, DateTimeOffset At, string Kind, uint ServiceId,
    string Service, string Message, bool Attention, Guid? OperationId, uint? TargetId,
    string? Target, bool MissingRegistration, DateTimeOffset? ResolvedAt = null, string? ShortName = null, string? Highlight = null)
{
    [JsonIgnore] public string Body => Highlight != null && Message.StartsWith(Highlight, StringComparison.Ordinal)
        ? Message[Highlight.Length..] : Message;
    [JsonIgnore] public string SourceLabel => ShortName ?? Service;
    [JsonIgnore] public bool Prompt => Kind == "COMMAND";
    [JsonIgnore] public bool Response => Kind is "TEXT" or "PREVIEW" or "ERROR" or "READY" or "NOTE" or "WARN" or "OK" or "CANCEL" or "PENDING" or "HINT" or "DEGRADED";
    [JsonIgnore] public bool Snapshot => Kind is "GROUP" or "HEALTHY" or "SERVICE";
    [JsonIgnore] public bool Log => !Prompt && !Response && !Snapshot;
    [JsonIgnore] public bool PlainText => Snapshot || Response;
    [JsonIgnore] public bool Note => Kind is "NOTE" or "GROUP" or "CANCEL" or "HINT";
    [JsonIgnore] public string Label => Kind switch
    {
        "FAILURE" => "[ERROR]", "WAIT" => "[WAIT]", "DONE" => "[DONE]",
        "PROBE" => "[EXEC]", "PROBE_WAIT" => "[WAIT]", "PROBE_OK" => "[OK]", "PROBE_ERROR" => "[ERROR]",
        _ when Attention => "[WARN]", "EXEC" or "SUBMIT" => "[EXEC]",
        "CHECK" or "RESTORED" or "WORLD" => "[OK]", _ => "[INFO]"
    };
    [JsonIgnore] public string Operation => OperationId is { } id && Kind is "SUBMIT" or "DONE" or "FAILURE" or "PROBE" or "PROBE_OK" or "PROBE_ERROR" or "PROBE_STOPPED" or "PROBE_WAIT" ? $"#{id.ToString("N")[..8]} " : "";
    [JsonIgnore] public string Time => At.ToString("HH:mm:ss");
    [JsonIgnore] public bool Resolved => ResolvedAt != null;
    [JsonIgnore] public bool HasOperation => OperationId != null;
    [JsonIgnore] public bool Error => Kind is "FAILURE" or "ERROR" or "PROBE_ERROR";
    [JsonIgnore] public bool Warning => Attention && !Error && ResolvedAt == null;
    [JsonIgnore] public bool Success => Kind is "DONE" or "RESTORED" or "READY" or "OK" or "PROBE_OK" || (Checking || Kind == "HEALTHY") && !Attention;
    [JsonIgnore] public bool Action => Kind is "EXEC" or "SUBMIT" or "ACCEPTED" or "PROBE" or "PREVIEW";
    [JsonIgnore] public bool Connection => Kind is "CONNECTION" or "AGENT";
    [JsonIgnore] public bool Checking => Kind is "CHECK" or "WORLD";
    [JsonIgnore] public bool Waiting => Kind is "WAIT" or "PENDING" or "PROBE_WAIT";
    [JsonIgnore] public string Description => Message +
        (ResolvedAt is { } time ? $"  ·  Resolved at {time:HH:mm:ss}" : "");
    [JsonIgnore] public string Detail => $"{At:d. M. yyyy HH:mm:ss zzz}  ·  {Service}" +
        (ServiceId == 0 ? "" : $"  (#{ServiceId})") +
        (Target != null ? $"  ·  target {Target}" : "") +
        (OperationId is { } id ? $"{Environment.NewLine}Operation  {id}" : "");
    internal string Format() => Prompt ? $"{Service} {Message}" : Response ? Message : $"[{At:yyyy-MM-dd HH:mm:ss}]  {Label,-7}  {Service}  ·  {Description}" +
        (Target != null ? $"  ·  target {Target}" : "") +
        (OperationId is { } id ? $"  [{id}]" : "");
    internal bool Matches(uint? service, bool problems, string query) =>
        (Prompt || Response || (service == null || ServiceId == service || TargetId == service) && (!problems || Attention)) &&
        (query.Length == 0 || Format().Contains(query, StringComparison.OrdinalIgnoreCase) || Log && (Label + " " + Operation).Contains(query, StringComparison.OrdinalIgnoreCase));
}
