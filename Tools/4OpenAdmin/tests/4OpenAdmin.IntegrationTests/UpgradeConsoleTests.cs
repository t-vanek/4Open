using System.Text.Json.Nodes;

namespace FourOpen.Admin.IntegrationTests;

public sealed class UpgradeConsoleTests
{
    [Fact]
    public void PreviewShowsTheExactImageAndRecoveryPolicy()
    {
        var plan = JsonNode.Parse("""
            {"revision":3,"mode":"Assisted","hash":"1234567890123456","changes":[
              {"action":"Replace","prepared":true,"target":{"name":"patch","node":"beta"},
               "image":"example/patch@sha256:0123456789","restore":{"packageSet":"stable"}}
            ]}
            """)!;
        var preview = InfrastructureConsole.Describe(plan);
        Assert.Contains("Prepare images", preview);
        Assert.Contains("example/patch@sha256:0123456789", preview);
        Assert.Contains("restore this service to stable", preview);
        plan["changes"]![0]!["restore"] = null;
        Assert.Contains("No automatic rollback", InfrastructureConsole.Describe(plan));
    }

    [Fact]
    public void ProgressIdentifiesTheFailedStepAndIgnoresUntrustedTerminalControls()
    {
        var status = JsonNode.Parse("""
            {"operationId":"op","status":"RolledBack","cursor":1,"stepCount":3,
             "currentStep":{"action":"Replace","target":{"name":"patch","node":"beta"}},
             "last":{"reason":"CandidateNotReady"}}
            """)!;
        var line = InfrastructureConsole.Progress(status);
        Assert.Contains("2/3 Replace patch on beta", line);
        Assert.Contains("Previous container restored", line);
        Assert.Contains("CandidateNotReady", line);
        status["last"]!["reason"] = "\u001b[0m";
        status["status"] = "Unknown";
        line = InfrastructureConsole.Progress(status);
        Assert.DoesNotContain("\u001b", line, StringComparison.Ordinal);
        Assert.Contains("Inspect the node", line);
    }
}
