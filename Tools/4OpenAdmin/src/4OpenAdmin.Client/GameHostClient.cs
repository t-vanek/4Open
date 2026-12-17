using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FourOpen.Admin.Client;

public sealed record GameHostTarget(string Node, string Service, long Generation, string ContainerId,
    Guid ProcessId, Guid OperationId, [property: JsonRequired] string? Outcome);

public sealed record GameHostPlan(Guid PlanId, Guid OperatorId, string Environment, string World,
    [property: JsonRequired] long Revision, DateTimeOffset ExpiresAt, string? Approval,
    string Phase, GameHostTarget[] Targets);

public sealed record GameHostPopulation(string Environment, string World, [property: JsonRequired] byte Channel, string Status,
    [property: JsonRequired] long? KnownPlayers, [property: JsonRequired] int? CoveredRegions,
    [property: JsonRequired] int? ExpectedRegions, [property: JsonRequired] long? OldestAgeMs);

/// <summary>Fixed, origin-relative routes for the opt-in GameWorld lab.</summary>
public sealed class GameHostClient
{
    private const string Root = "/infrastructure/v2/game-hosts/";
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 8,
        AllowDuplicateProperties = false, RespectNullableAnnotations = true
    };
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;

    internal GameHostClient(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        _send = send;

    private async Task<byte[]> Request(string route, CancellationToken token, object? body = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, Root + route);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await _send(request, limit.Token);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException("Game Host access denied.");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Game Host request failed (HTTP {(int)response.StatusCode}).",
                null, response.StatusCode);
        await response.Content.LoadIntoBufferAsync(route == "history" ? 4 << 20 : 256 << 10, limit.Token);
        return await response.Content.ReadAsByteArrayAsync(limit.Token);
    }

    private static InvalidDataException Invalid() => new("Invalid Game Host response.");

    private static T Parse<T>(byte[] data) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(data, Json) ?? throw Invalid(); }
        catch (JsonException) { throw Invalid(); }
    }

    private static bool Name(string? value) => value is { Length: > 0 and <= 40 } &&
        char.IsAsciiLetterLower(value[0]) &&
        value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    // Only bounded identifiers and known outcomes may reach a terminal or a confirmation prompt.
    private static GameHostPlan Check(GameHostPlan plan, Guid? id = null, bool preview = false)
    {
        if (plan == null || plan.PlanId == Guid.Empty || id != null && id != plan.PlanId ||
            plan.OperatorId == Guid.Empty || !Name(plan.Environment) || !Name(plan.World) ||
            plan.Revision < 0 || plan.ExpiresAt == default ||
            plan.Phase is not ("Preview" or "Pending" or "Closed") ||
            (preview ? plan.Phase != "Preview" || plan.Approval is not { Length: 64 } ||
                !plan.Approval.All(char.IsAsciiHexDigitUpper) : plan.Approval != null) ||
            plan.Targets is not { Length: > 0 })
            throw Invalid();
        var services = new HashSet<string>(StringComparer.Ordinal);
        var operations = new HashSet<Guid>();
        foreach (var t in plan.Targets)
            if (t == null || !Name(t.Node) || !Name(t.Service) || !services.Add(t.Service) ||
                t.Generation <= 0 || t.ProcessId == Guid.Empty || t.OperationId == Guid.Empty ||
                !operations.Add(t.OperationId) || t.ContainerId is not { Length: 64 } ||
                !t.ContainerId.All(char.IsAsciiHexDigitLower) ||
                t.Outcome is not (null or "Succeeded" or "Denied" or "Conflict" or "Unavailable" or "Unknown") ||
                plan.Phase == "Preview" && t.Outcome != null)
                throw Invalid();
        return plan;
    }

    public async Task<string> DraftAsync(CancellationToken token) =>
        new UTF8Encoding(false, true).GetString(await Request("draft", token));

    public async Task<GameHostPlan> PreviewAsync(string yaml, CancellationToken token) =>
        Check(Parse<GameHostPlan>(await Request("preview", token, new { yaml })), preview: true);

    public async Task<GameHostPlan> PreviewHostAsync(string yaml, string service, CancellationToken token)
    {
        if (!Name(service)) throw new InvalidDataException("Expected a valid Game Host service name.");
        var plan = Check(Parse<GameHostPlan>(await Request("preview-host", token, new { yaml, service })), preview: true);
        if (plan.Targets is not [var target] || target.Service != service) throw Invalid();
        return plan;
    }

    public async Task<GameHostPlan> ConfirmAsync(GameHostPlan preview, CancellationToken token)
    {
        Check(preview, preview: true);
        var result = Check(Parse<GameHostPlan>(await Request("confirm", token,
            new { preview.PlanId, preview.Approval })), preview.PlanId);
        if (result.Phase == "Preview" || result.OperatorId != preview.OperatorId ||
            result.Environment != preview.Environment || result.World != preview.World ||
            result.Revision != preview.Revision || result.ExpiresAt != preview.ExpiresAt ||
            !result.Targets.Select(t => t with { Outcome = null }).SequenceEqual(preview.Targets))
            throw Invalid();
        return result;
    }

    public async Task<GameHostPlan> StatusAsync(Guid planId, CancellationToken token) =>
        Check(Parse<GameHostPlan>(await Request($"status/{planId:D}", token)), planId);

    public async Task<GameHostPlan> VerifyAsync(Guid planId, CancellationToken token) =>
        Check(Parse<GameHostPlan>(await Request("verify", token, new { planId })), planId);

    public async Task<GameHostPopulation> PopulationAsync(byte channel, CancellationToken token)
    {
        var report = Parse<GameHostPopulation>(await Request($"population/{channel}", token));
        if (!Name(report.Environment) || !Name(report.World) || report.Channel != channel)
            throw Invalid();

        bool measured = report is { KnownPlayers: >= 0, OldestAgeMs: >= 0, CoveredRegions: > 0 };
        bool valid = report.Status switch
        {
            "Complete" => measured && report.CoveredRegions == report.ExpectedRegions,
            "Partial" => measured && report.CoveredRegions < report.ExpectedRegions,
            "Empty" => report is { KnownPlayers: null, OldestAgeMs: null, CoveredRegions: 0, ExpectedRegions: >= 0 },
            "Unknown" => report is { KnownPlayers: null, OldestAgeMs: null, CoveredRegions: null, ExpectedRegions: null },
            _ => false
        };
        return valid ? report : throw Invalid();
    }

    public async Task<GameHostPlan[]> HistoryAsync(CancellationToken token)
    {
        var plans = Parse<GameHostPlan[]>(await Request("history", token));
        if (plans.Length > 20) throw Invalid();
        foreach (var plan in plans) Check(plan);
        return plans;
    }
}
