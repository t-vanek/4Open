using FourOpen.Communication;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

internal sealed class DockerEvents(HttpClient client, Catalog catalog) : BackgroundService
{
    // Events wake the observer. Only an authoritative inventory can attest to the resulting state.
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(1);

    internal static async Task<Uri> Negotiate(HttpClient unversioned)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var info = await unversioned.GetFromJsonAsync<JsonNode>("version", limit.Token);
        var high = Version.Parse((string)info!["ApiVersion"]!);
        var low = Version.Parse((string)info["MinAPIVersion"]!);
        var selected = high < new Version(1, 52) ? high : new Version(1, 52);
        if (selected < low || selected < new Version(1, 44) || (string?)info["Os"] != "linux")
            throw new InvalidOperationException("Unsupported Docker API or OS");
        return new Uri(unversioned.BaseAddress!, "v" + selected.ToString(2) + "/");
    }

    internal async Task<bool> Wait(CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try { return await _changes.Reader.ReadAsync(limit.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var filters = JsonSerializer.Serialize(new { type = new[] { "container" }, label = new[]
            { "io.4open.instance=" + catalog.Instance, "io.4open.environment=" + catalog.Environment } });
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var stream = await client.GetStreamAsync("events?filters=" + Uri.EscapeDataString(filters), stoppingToken);
                _changes.Writer.TryWrite(true);
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(stoppingToken) != null) _changes.Writer.TryWrite(true);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException) { }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }
}
