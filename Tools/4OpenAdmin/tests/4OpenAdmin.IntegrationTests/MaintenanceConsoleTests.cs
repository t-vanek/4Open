using System.Text.Json.Nodes;

namespace FourOpen.Admin.IntegrationTests;

public sealed class MaintenanceConsoleTests
{
    [Fact]
    public void ShutdownAndAdmissionPreviewsExplainTheirConsequences()
    {
        var proposal = JsonNode.Parse("""
            {"revision":1,"hash":"0123456789abcdef","mode":"Assisted","transition":"On","maintenance":"On",
             "changes":[{"action":"Drain","target":{"name":"map","node":"beta","type":"Map"}}]}
            """)!;
        var plan = InfrastructureConsole.Describe(proposal);
        Assert.Contains("Maintenance ON", plan);
        Assert.Contains("Disconnect players", plan);
        Assert.Contains("SQL save confirmation", plan);
        proposal["transition"] = "Off";
        proposal["maintenance"] = "Off";
        proposal["changes"] = new JsonArray();
        Assert.Contains("before admitting players", InfrastructureConsole.Describe(proposal));
        var state = JsonNode.Parse("""
            {"operationId":"op","status":"Unknown","maintenance":"On","last":{"reason":"SaveUnconfirmed"}}
            """)!;
        var progress = InfrastructureConsole.Progress(state);
        Assert.Contains("Maintenance On", progress);
        Assert.Contains("SaveUnconfirmed", progress);
    }
}
