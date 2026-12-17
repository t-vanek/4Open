using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace FourOpen.Admin.Client.Tests;

public sealed class GameHostClientTests
{
    private const string Root = "/infrastructure/v2/game-hosts/";
    private static GameHostPlan Preview() => new(Guid.NewGuid(), Guid.NewGuid(), "lab", "europe", 0,
        DateTimeOffset.UtcNow.AddSeconds(30), new string('A', 64), "Preview",
        [new("node-a", "host-a", 3, new('a', 64), Guid.NewGuid(), Guid.NewGuid(), null),
         new("node-b", "host-b", 7, new('b', 64), Guid.NewGuid(), Guid.NewGuid(), null)]);

    private static HttpResponseMessage Reply<T>(T value) => new(HttpStatusCode.OK)
        { Content = JsonContent.Create(value) };
    private static GameHostClient Respond(HttpResponseMessage response) => new((_, _) => Task.FromResult(response));

    [Fact]
    public async Task GroupRestartUsesTheOriginalRoutesAndOnlyPreviewReceivesTheYaml()
    {
        var plan = Preview();
        const string yaml = "kind: GameWorld\r\n";
        var result = plan with
        {
            Approval = null, Phase = "Closed",
            Targets = plan.Targets.Select(t => t with { Outcome = "Succeeded" }).ToArray()
        };
        var sent = new List<(HttpMethod Method, string Route, string? Body)>();
        var client = new GameHostClient(async (request, token) =>
        {
            var path = request.RequestUri!.OriginalString;
            sent.Add((request.Method, path, request.Content == null ? null : await request.Content.ReadAsStringAsync(token)));
            return path switch
            {
                Root + "draft" => new(HttpStatusCode.OK) { Content = new StringContent(yaml, Encoding.UTF8, "application/yaml") },
                Root + "preview" => Reply(plan),
                Root + "history" => Reply(new[] { result }),
                _ => Reply(result)
            };
        });
        var draft = await client.DraftAsync(default);
        Assert.Equal(yaml, draft);
        var preview = await client.PreviewAsync(draft, default);
        var confirmed = await client.ConfirmAsync(preview, default);
        Assert.Null(confirmed.Approval);
        Assert.All(confirmed.Targets, t => Assert.Equal("Succeeded", t.Outcome));
        var id = plan.PlanId;
        Assert.Equal(id, (await client.StatusAsync(id, default)).PlanId);
        Assert.Equal(id, (await client.VerifyAsync(id, default)).PlanId);
        Assert.Equal(id, Assert.Single(await client.HistoryAsync(default)).PlanId);
        Assert.Equal(new (HttpMethod, string, string?)[]
        {
            (HttpMethod.Get, Root + "draft", null),
            (HttpMethod.Post, Root + "preview", JsonSerializer.Serialize(new { yaml })),
            (HttpMethod.Post, Root + "confirm", JsonSerializer.Serialize(new { planId = id, approval = plan.Approval })),
            (HttpMethod.Get, Root + "status/" + id, null),
            (HttpMethod.Post, Root + "verify", JsonSerializer.Serialize(new { planId = id })),
            (HttpMethod.Get, Root + "history", null)
        }, sent);
    }

    [Fact]
    public async Task SelectedHostUsesADedicatedPreviewAndTheOriginalConfirmation()
    {
        var group = Preview();
        var selected = group with { Targets = [group.Targets[1]] };
        var closed = selected with
        {
            Approval = null, Phase = "Closed", Targets = [selected.Targets[0] with { Outcome = "Succeeded" }]
        };
        var sent = new List<(string Route, string Body)>();
        var client = new GameHostClient(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            sent.Add((request.RequestUri!.OriginalString, await request.Content!.ReadAsStringAsync(token)));
            return Reply(sent.Count == 1 ? selected : closed);
        });
        const string yaml = "kind: GameWorld\r\n";
        const string service = "host-b";
        var preview = await client.PreviewHostAsync(yaml, service, default);
        Assert.Equal(service, Assert.Single(preview.Targets).Service);
        Assert.Equal("Succeeded", Assert.Single((await client.ConfirmAsync(preview, default)).Targets).Outcome);
        Assert.Equal(new[]
        {
            (Root + "preview-host", JsonSerializer.Serialize(new { yaml, service })),
            (Root + "confirm", JsonSerializer.Serialize(new { planId = selected.PlanId, approval = selected.Approval }))
        }, sent);
    }

    [Fact]
    public async Task InvalidSelectionNeverSendsYamlAndAnInvalidResponseNeverFallsBackToTheGroup()
    {
        var never = new GameHostClient((_, _) => throw new InvalidOperationException("Unexpected network request"));
        foreach (var service in new[] { "", " ", "Host-a", "1host", "host-a ", "host-a/other", "host-a\n", new string('a', 41) })
            await Assert.ThrowsAsync<InvalidDataException>(() => never.PreviewHostAsync("yaml", service, default));
        var group = Preview();
        foreach (var response in new[]
        {
            group, group with { Targets = [] }, group with { Targets = [group.Targets[1]] },
            group with { Targets = [group.Targets[0]], Approval = null }
        })
        {
            int calls = 0;
            var client = new GameHostClient((request, _) =>
            {
                calls++;
                Assert.Equal(Root + "preview-host", request.RequestUri!.OriginalString);
                return Task.FromResult(Reply(response));
            });
            await Assert.ThrowsAsync<InvalidDataException>(() => client.PreviewHostAsync("yaml", "host-a", default));
            Assert.Equal(1, calls);
        }
        var absent = Respond(new HttpResponseMessage(HttpStatusCode.NotFound));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => absent.PreviewHostAsync("yaml", "host-a", default));
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
    }

    [Fact]
    public async Task PopulationUsesOneGetForTheRequestedChannelAndDistinguishesZeroFromMissing()
    {
        foreach (var report in new GameHostPopulation[]
        {
            new("lab", "europe", 0, "Complete", 1, 1, 1, 0),
            new("lab", "europe", 1, "Complete", 0, 1, 1, 0),
            new("lab", "europe", 255, "Partial", 4_000_000_000L, 3, 4, 350),
            new("lab", "europe", 1, "Empty", null, 0, 2, null),
            new("lab", "europe", 1, "Empty", null, 0, 0, null),
            new("lab", "europe", 1, "Unknown", null, null, null, null)
        })
        {
            int calls = 0;
            var client = new GameHostClient((req, _) =>
            {
                calls++;
                Assert.Equal(HttpMethod.Get, req.Method);
                Assert.Equal(Root + "population/" + report.Channel, req.RequestUri!.OriginalString);
                Assert.Null(req.Content);
                return Task.FromResult(Reply(report));
            });
            Assert.Equal(report, await client.PopulationAsync(report.Channel, default));
            Assert.Equal(1, calls);
        }
        var missing = JsonSerializer.SerializeToNode(new GameHostPopulation(
            "lab", "europe", 0, "Complete", 1, 1, 1, 0), JsonSerializerOptions.Web)!.AsObject();
        Assert.True(missing.Remove("channel"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Respond(Reply(missing)).PopulationAsync(0, default));
    }

    [Fact]
    public async Task PopulationRequiresMatchingChannelValidIdentifiersAndConsistentCoverage()
    {
        var full = new GameHostPopulation("lab", "europe", 1, "Complete", 0, 2, 2, 350);
        var partial = full with { Status = "Partial", CoveredRegions = 1 };
        var empty = new GameHostPopulation("lab", "europe", 1, "Empty", null, 0, 2, null);
        var unknown = new GameHostPopulation("lab", "europe", 1, "Unknown", null, null, null, null);
        foreach (var invalid in new[]
        {
            full with { Environment = "lab\u001b[0m" }, full with { World = "europe\n" },
            full with { Channel = 2 }, full with { Status = "complete" }, full with { Status = "Other" },
            full with { KnownPlayers = -1 }, full with { OldestAgeMs = -1 }, full with { KnownPlayers = null },
            full with { OldestAgeMs = null }, full with { CoveredRegions = 0, ExpectedRegions = 0 },
            full with { ExpectedRegions = 3 }, full with { ExpectedRegions = null },
            partial with { CoveredRegions = 0 }, partial with { ExpectedRegions = 1 },
            partial with { ExpectedRegions = null }, partial with { CoveredRegions = 3 },
            partial with { KnownPlayers = -1 }, partial with { OldestAgeMs = null },
            empty with { KnownPlayers = 0 }, empty with { OldestAgeMs = 0 }, empty with { CoveredRegions = 1 },
            empty with { ExpectedRegions = null }, empty with { ExpectedRegions = -1 },
            unknown with { KnownPlayers = 0 }, unknown with { CoveredRegions = 0 },
            unknown with { ExpectedRegions = 0 }, unknown with { OldestAgeMs = 0 }
        })
            await Assert.ThrowsAsync<InvalidDataException>(() => Respond(Reply(invalid)).PopulationAsync(1, default));
    }

    [Fact]
    public async Task PopulationRequiresExplicitNullsEvenWhenTheCountIsUnknown()
    {
        var report = new GameHostPopulation("lab", "europe", 1, "Unknown", null, null, null, null);
        foreach (var field in new[] { "knownPlayers", "coveredRegions", "expectedRegions", "oldestAgeMs" })
        {
            var json = JsonSerializer.SerializeToNode(report, JsonSerializerOptions.Web)!.AsObject();
            Assert.True(json.Remove(field));
            await Assert.ThrowsAsync<InvalidDataException>(() => Respond(Reply(json)).PopulationAsync(1, default));
        }
    }

    [Fact]
    public async Task LostConfirmationIsNeverRepeatedAndVerificationOnlyLooksUpTheOriginalPlan()
    {
        var plan = Preview();
        var calls = new List<string>();
        var client = new GameHostClient((req, _) =>
        {
            calls.Add(req.RequestUri!.OriginalString);
            if (calls.Count == 1) throw new HttpRequestException("Response lost");
            return Task.FromResult(Reply(plan with
            {
                Approval = null, Phase = "Pending",
                Targets = [plan.Targets[0] with { Outcome = "Unknown" }, plan.Targets[1]]
            }));
        });
        await Assert.ThrowsAsync<HttpRequestException>(() => client.ConfirmAsync(plan, default));
        Assert.Single(calls);
        var current = await client.VerifyAsync(plan.PlanId, default);
        Assert.Equal("Unknown", current.Targets[0].Outcome);
        Assert.Null(current.Targets[1].Outcome);
        Assert.Equal([Root + "confirm", Root + "verify"], calls);
    }

    [Fact]
    public async Task RefusesMismatchedResultsAndDoesNotConfirmAnIncompletePreview()
    {
        var plan = Preview();
        var result = plan with { Phase = "Pending", Approval = null };
        foreach (var other in new[]
        {
            result with { PlanId = Guid.NewGuid() }, result with { World = "another" },
            result with { Revision = 1 }, result with { OperatorId = Guid.NewGuid() },
            result with { Targets = [plan.Targets[1], plan.Targets[0]] },
            result with { Targets = [plan.Targets[0] with { Generation = 4 }, plan.Targets[1]] },
            result with { Targets = [plan.Targets[0], plan.Targets[1] with { OperationId = Guid.NewGuid() }] }
        })
            await Assert.ThrowsAsync<InvalidDataException>(() => Respond(Reply(other)).ConfirmAsync(plan, default));
        var never = new GameHostClient((_, _) => throw new InvalidOperationException("Unexpected network request"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            never.ConfirmAsync(plan with { Approval = plan.Approval![..12] }, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => never.ConfirmAsync(result, default));
    }

    [Fact]
    public async Task RefusesControlCharactersDuplicateIdentifiersUnknownOutcomesAndExcessiveHistory()
    {
        var plan = Preview();
        var first = plan.Targets[0];
        foreach (var invalid in new[]
        {
            plan with { Environment = "lab\u001b[0m" }, plan with { Approval = "short" },
            plan with { Phase = "Closed" }, plan with { Targets = [] },
            plan with { Targets = [first, first] }, plan with { Targets = [first with { Service = "x\r\nsecret" }] },
            plan with { Targets = [first with { ContainerId = "\u001b" + first.ContainerId[1..] }] },
            plan with { Targets = [first with { Outcome = "Succeeded" }] }
        })
            await Assert.ThrowsAsync<InvalidDataException>(() => Respond(Reply(invalid)).PreviewAsync("yaml", default));
        var status = plan with { Phase = "Closed", Approval = null };
        var unknown = status with { Targets = [first with { Outcome = "Invalid" }] };
        await Assert.ThrowsAsync<InvalidDataException>(() => Respond(Reply(unknown)).StatusAsync(plan.PlanId, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Respond(Reply(Enumerable.Repeat(status, 21).ToArray())).HistoryAsync(default));
        await Assert.ThrowsAsync<InvalidDataException>(() => Respond(Reply(new[] { plan })).HistoryAsync(default));
    }

    [Fact]
    public async Task MissingOutcomeIsNotProofThatARestartWasNeverIssued()
    {
        var plan = Preview();
        var result = plan with { Phase = "Pending", Approval = null };
        var json = JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web)!;
        Assert.True(json["targets"]![0]!.AsObject().Remove("outcome"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Respond(Reply(json)).ConfirmAsync(plan, default));
    }

    [Fact]
    public async Task ErrorsDoNotExposeServerContentOrRepeatTheRequest()
    {
        var count = 0;
        var client = new GameHostClient((_, _) =>
        {
            count++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
                { Content = JsonContent.Create(new { error = "private\u001b[0m" }) });
        });
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.ConfirmAsync(Preview(), default));
        Assert.Equal(HttpStatusCode.Conflict, ex.StatusCode);
        Assert.DoesNotContain("private", ex.Message);
        Assert.Equal(1, count);
    }
}
