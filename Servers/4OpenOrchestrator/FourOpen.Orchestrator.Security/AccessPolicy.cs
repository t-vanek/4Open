using Microsoft.Extensions.Configuration;

namespace FourOpen.Orchestrator.Host;

public sealed class AccessPolicy(IConfiguration config)
{
    public const string Search = "items.search";
    public const string Announce = "announcements.send";
    public const string AnnounceAll = "announcements.send.all";
    public const string GameOperations = "game.operations.read.own";
    public const string Read = "services.read";
    public const string AutoStart = "services.autostart.write";
    public const string Versions = "deployment.preversions.read";
    public const string Start = "services.start";
    public const string Stop = "services.stop";
    public const string Reconnect = "services.reconnect";
    public const string Restart = "services.restart-policy.write";
    public const string Operations = "operations.read.own";
    public const string Audit = "audit.read";
    public const string AgentRead = "agents.read";
    public const string AgentAutomation = "agents.automation";
    public const string AgentControl = "agents.control";
    public const string AgentProbe = "agents.probe";

    public bool CanReadAgent(Operator op) => Can(op, AgentRead) && AllowsServiceGroup(op, 0);

    public bool CanUseNode(Operator op, Guid node)
    {
        static bool Includes(string? list, Guid id) => list == null || list.Split(',')
            .Any(s => Guid.TryParse(s.Trim(), out var parsed) && parsed == id);
        return node != Guid.Empty && CanReadAgent(op) &&
            Includes(config[$"AgentAccess:Roles:{op.Role}"], node) &&
            Includes(config[$"AgentAccess:Operators:{op.Id:D}"], node);
    }

    public static string? ForService(string action) => action switch
    {
        "Start" => Start, "Stop" => Stop, "Reconnect" => Reconnect, "RestartPolicy" => Restart, "AutoStart" => AutoStart, _ => null
    };

    public static bool IsServiceAction(string action) => action == "Restart" || ForService(action) != null;

    // Restart changes two process states. A single grant (including restart-policy.write) is insufficient.
    public bool CanService(Operator op, string action) => action == "Restart"
        ? Can(op, Stop) && Can(op, Start) : Can(op, ForService(action));

    // An override can narrow a role. A misspelt or empty list cannot grant extra privileges.
    public string[] Permissions(Operator op)
    {
        string[] defaults = op.Role switch
        {
            1 => [Read, AgentRead, AgentProbe, Versions, AutoStart, Start, Stop, Reconnect, Restart, Operations, Audit, Search, Announce, AnnounceAll, GameOperations],
            2 => [Read, AgentRead, AgentProbe, Versions, AutoStart, Start, Stop, Reconnect, Restart, Operations, Announce, GameOperations],
            3 or 4 => [Read, AgentRead, AutoStart, Start, Stop, Reconnect, Restart, Operations, Announce, GameOperations],
            5 => [Read, Announce, GameOperations],
            6 or 7 => [Read],
            _ => []
        };
        var allowed = config[$"Permissions:{op.Role}"];
        // Remote writes require an explicit role grant, including for administrators.
        if (allowed != null && op.Role is 1 or 2) defaults = [.. defaults, AgentControl, AgentAutomation];
        return allowed == null ? defaults : defaults.Intersect(allowed.Split(',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.Ordinal).ToArray();
    }

    // Optionally narrow game commands by role and again by personal operator ID.
    public bool InGroup(Operator op, byte group)
    {
        bool Allows(string? list) => list == null || list.Split(',', StringSplitOptions.TrimEntries)
            .Any(s => byte.TryParse(s, out var value) && value == group);
        return group != 0 && Allows(config[$"GameGroups:Roles:{op.Role}"]) &&
            Allows(config[$"GameGroups:Operators:{op.Id:D}"]);
    }

    public byte[]? ServiceGroups(Operator op)
    {
        static HashSet<byte>? Parse(string? list)
        {
            if (list == null) return null;
            var groups = new HashSet<byte>();
            foreach (var item in list.Split(',', StringSplitOptions.TrimEntries))
                if (byte.TryParse(item, out var group)) groups.Add(group);
            return groups;
        }
        var role = Parse(config[$"ServiceGroups:Roles:{op.Role}"]);
        var personal = Parse(config[$"ServiceGroups:Operators:{op.Id:D}"]);
        if (role != null && personal != null) role.IntersectWith(personal);
        return (role ?? personal)?.Order().ToArray();
    }

    public bool AllowsServiceGroup(Operator op, byte? group) =>
        ServiceGroups(op) is not { } allowed || group.HasValue && allowed.Contains(group.Value);

    public bool Can(Operator op, string? action)
    {
        var grants = Permissions(op);
        return action != null && grants.Contains(Read) && grants.Contains(action);
    }
}
