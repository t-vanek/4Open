using System.Text.Json;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

internal static class ControlConsole
{
    internal static async Task<int> Run(Uri server, CancellationToken token)
    {
        await using var session = await AdminSessionV2.SignInAsync(server, token, async (nodes, ct) =>
        {
            for (var i = 0; i < nodes.Count; i++) Console.WriteLine($"{i + 1}. {nodes[i].Name}");
            Console.Write("Select instance > ");
            if (!int.TryParse(await Console.In.ReadLineAsync(ct), out var index) || index < 1 || index > nodes.Count)
                throw new ControlException("InvalidAgent");
            return nodes[index - 1];
        });
        if (session.SelectedAgent is { } node) Console.WriteLine($"Instance {node.Name} ({node.Target.EnvironmentId})");
        Console.WriteLine("Connected. Type help for commands.");
        using var updates = session.Events.Subscribe<AutoStartChanged>((e, _) =>
        {
            Console.WriteLine($"AutoStart = {e.Enabled}");
            return ValueTask.CompletedTask;
        });
        ServiceHistoryQuery? history = null;
        AuditSearchQuery? audit = null;
        while (!session.Completion.IsCompleted)
        {
            var input = Console.In.ReadLineAsync(token).AsTask();
            if (await Task.WhenAny(input, session.Completion) != input) break;
            if (await input is not { } line) return 0;
            var parts = line.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var id = Guid.NewGuid();
            try
            {
                object result;
                var fields = line.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                var until = DateTimeOffset.UtcNow;
                if (parts is not ["more"]) { history = null; audit = null; }
                switch (parts)
                {
                    case ["disconnect"]: return 0;
                    case ["overview"]: result = await session.GetInstanceOverviewAsync(token); break;
                    case ["infrastructure"]: result = await session.GetInfrastructureAsync(token); break;
                    case ["instance"]: result = await session.GetInstanceAsync(token); break;
                    case ["services"]: result = session.State.Services; break;
                    case ["global"]:
                        var frame = session.ReadMonitoring();
                        result = new { frame.Source, frame.Host, Services = frame.GlobalServices.Select(s =>
                            new { Service = s, Sample = frame.Samples.GetValueOrDefault(s.Id) }) };
                        break;
                    case ["machines"]: result = session.State.Machines; break;
                    case ["groups"]: result = session.State.Groups; break;
                    case ["status"]: result = new { Live = session.LiveSnapshot != null, session.Generation, session.SupportsInstance, session.SupportsServicePlans, session.SupportsServiceHistory, session.SupportsAuditSearch, session.State.AutoStart, session.Permissions }; break;
                    case ["refresh"]: await session.RefreshServicesAsync(token); result = session.State; break;
                    case ["monitor"]: result = session.State.Latest; break;
                    case ["diagnostics"]: result = session.Diagnostics; break;
                    case ["audit"]: result = await session.GetAuditAsync(token: token); break;
                    case ["history"]: case ["history", _]:
                    case ["more"] when history != null:
                        uint? filter = null;
                        if (parts.Length == 2)
                        {
                            if (!uint.TryParse(parts[1], out var serviceId)) goto default;
                            filter = serviceId;
                        }
                        var list = history ?? new(id, until.AddDays(-1), until, filter);
                        var page = await session.ListMyServiceActionsAsync(list with { RequestId = id }, token);
                        history = page.Continuation == null ? null : list with { Continuation = page.Continuation };
                        result = new { page.Items, More = history != null };
                        break;
                    case ["audit-search"]: case ["audit-search", _]: case ["audit-search", _, _]:
                    case ["more"] when audit != null:
                        Guid actor = default, action = default;
                        if (parts.Length > 1 && !Guid.TryParse(parts[1], out actor) ||
                            parts.Length > 2 && !Guid.TryParse(parts[2], out action)) goto default;
                        var query = audit ?? new(id, until.AddDays(-1), until,
                            parts.Length > 1 ? actor : null, parts.Length > 2 ? action : null);
                        var events = await session.SearchAuditAsync(query with { RequestId = id }, token);
                        audit = events.Continuation == null ? null : query with { Continuation = events.Continuation };
                        result = new { events.Items, More = audit != null };
                        break;
                    case ["probe"]: result = await session.ProbeAsync(token); break;
                    case ["preversions"]: case ["preversions", _]:
                        result = await session.GetPreVersionsAsync(parts.ElementAtOrDefault(1), token);
                        break;
                    case ["items", var group, ..] when fields.Length == 3 && byte.TryParse(group, out var groupId):
                        var search = fields[2].Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                        if (!ushort.TryParse(search[0], out var itemId)) goto default;
                        result = await session.FindItemsAsync(new(id, groupId, itemId, search.ElementAtOrDefault(1)), token);
                        break;
                    case ["announce", var scope, ..] when fields.Length == 3:
                        byte? targetGroup = scope == "all" ? null : byte.TryParse(scope, out var g) ? g : (byte)0;
                        if (targetGroup == 0) goto default;
                        result = await session.PreviewAnnouncementAsync(new(id, targetGroup, scope == "all", fields[2]), token);
                        break;
                    case ["send", var preview] when Guid.TryParse(preview, out var previewId):
                        Console.WriteLine($"OperationId = {id}");
                        result = await session.SendAnnouncementAsync(new(Guid.NewGuid(), id, previewId), token);
                        break;
                    case ["game-operation", var game] when Guid.TryParse(game, out var gameId):
                        result = await session.GetGameOperationAsync(gameId, token);
                        break;
                    case ["operation", var value] when Guid.TryParse(value, out var operation):
                        result = await session.GetOperationAsync(operation, token);
                        break;
                    case ["progress", var progress] when Guid.TryParse(progress, out var progressId):
                        var receipt = await session.GetServiceActionReportAsync(progressId, token);
                        var state = ServiceReadinessEvaluator.Evaluate(receipt, session.ReadMonitoring());
                        Console.WriteLine(JsonSerializer.Serialize(state, new JsonSerializerOptions
                        {
                            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
                        }));
                        continue;
                    case ["report", var report] when Guid.TryParse(report, out var reportId):
                        result = await session.GetServiceActionReportAsync(reportId, token);
                        break;
                    case ["confirm", var plan] when Guid.TryParse(plan, out var planId):
                        Console.WriteLine($"OperationId = {id}");
                        result = await session.ExecuteServiceActionAsync(new(Guid.NewGuid(), id, planId), token);
                        break;
                    case ["autostart", "on" or "off"]:
                        result = await session.PreviewServiceActionAsync(new(id, 0, "AutoStart", parts[1] == "on"), token);
                        break;
                    case ["recovery" or "maintenance", var managed, "on" or "off"] when uint.TryParse(managed, out var managedId):
                        if (session.ControlTarget == null) throw new ControlException("Forbidden");
                        result = await session.PreviewServiceActionAsync(new(id, managedId,
                            parts[0] == "recovery" ? "Recovery" : "Maintenance", parts[2] == "on"), token);
                        break;
                    case ["restart-policy", var member, "on" or "off"] when uint.TryParse(member, out var memberId):
                        result = await session.PreviewServiceActionAsync(new(id, memberId, "RestartPolicy", parts[2] == "on"), token);
                        break;
                    case ["start" or "stop" or "restart" or "reconnect", var target] when uint.TryParse(target, out var service):
                        result = await session.PreviewServiceActionAsync(new(id, service,
                            parts[0] switch { "start" => "Start", "stop" => "Stop", "restart" => "Restart", _ => "Reconnect" }), token);
                        break;
                    default:
                        Console.WriteLine("overview, infrastructure, instance, services, global, machines, groups, status, refresh, monitor, diagnostics, probe, history [SERVICE_ID], audit, audit-search [OPERATOR_GUID [OPERATION_GUID]], more, preversions [cursor], autostart on|off, start|stop|restart|reconnect ID, restart-policy ID on|off, recovery ID on|off, maintenance ID on|off, confirm PLAN_GUID, operation GUID, report GUID, progress GUID, items GROUP ID [NAME], announce GROUP|all TEXT, send PREVIEW_GUID, game-operation GUID, disconnect");
                        continue;
                }
                Console.WriteLine(JsonSerializer.Serialize(result));
                if (result is ServiceActionPlan review)
                    Console.WriteLine($"Review all affected services. To submit before {review.ExpiresUtc:O} use confirm {review.PlanId}");
            }
            catch (ControlException ex) { Console.Error.WriteLine(ex.Code); }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                Console.Error.WriteLine("No confirmed response. Check the operation ID before submitting another change.");
            }
        }
        return 1;
    }
}
