using System.Text.Json;
using FourOpen.Admin.Client;
using FourOpen.Control.Contracts.V2;

internal static class ControlConsole
{
    internal static async Task<int> Run(Uri server, CancellationToken token)
    {
        await using var session = await AdminSessionV2.SignInAsync(server, token);
        Console.WriteLine("Connected. Type help for commands.");
        using var updates = session.Events.Subscribe<AutoStartChanged>((e, _) =>
        {
            Console.WriteLine($"AutoStart = {e.Enabled}");
            return ValueTask.CompletedTask;
        });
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
                switch (parts)
                {
                    case ["disconnect"]: return 0;
                    case ["services"]: result = session.State.Services; break;
                    case ["machines"]: result = session.State.Machines; break;
                    case ["groups"]: result = session.State.Groups; break;
                    case ["status"]: result = new { Live = session.LiveSnapshot != null, session.Generation, session.State.AutoStart, session.Permissions }; break;
                    case ["refresh"]: await session.RefreshServicesAsync(token); result = session.State; break;
                    case ["monitor"]: result = session.State.Latest; break;
                    case ["diagnostics"]: result = session.Diagnostics; break;
                    case ["audit"]: result = await session.GetAuditAsync(token: token); break;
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
                    case ["autostart", "on" or "off"]:
                        Console.WriteLine($"OperationId = {id}");
                        result = await session.SetAutoStartAsync(new(Guid.NewGuid(), id,
                            session.State.AutoStart.SettingsRevision, parts[1] == "on"), token);
                        break;
                    case ["start" or "stop" or "reconnect", var target] when uint.TryParse(target, out var service):
                        Console.WriteLine($"OperationId = {id}");
                        result = await session.ControlServiceAsync(new(Guid.NewGuid(), id, service,
                            parts[0] switch { "start" => "Start", "stop" => "Stop", _ => "Reconnect" }), token);
                        break;
                    default:
                        Console.WriteLine("services, machines, groups, status, refresh, monitor, diagnostics, probe, audit, preversions [cursor], autostart on|off, start|stop|reconnect ID, operation GUID, items GROUP ID [NAME], announce GROUP|all TEXT, send PREVIEW_GUID, game-operation GUID, disconnect");
                        continue;
                }
                Console.WriteLine(JsonSerializer.Serialize(result));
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
