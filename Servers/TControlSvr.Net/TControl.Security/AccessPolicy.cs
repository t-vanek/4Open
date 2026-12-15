using Microsoft.Extensions.Configuration;

namespace TControl.Host;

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

    public static string? ForService(string action) => action switch
    {
        "Start" => Start, "Stop" => Stop, "Reconnect" => Reconnect, "RestartPolicy" => Restart, "AutoStart" => AutoStart, _ => null
    };

    // An override can narrow a role. A misspelt or empty list cannot grant extra privileges.
    public string[] Permissions(Operator op)
    {
        string[] defaults = op.Role switch
        {
            1 => [Read, Versions, AutoStart, Start, Stop, Reconnect, Restart, Operations, Audit, Search, Announce, AnnounceAll, GameOperations],
            2 => [Read, Versions, AutoStart, Start, Stop, Reconnect, Restart, Operations, Announce, GameOperations],
            3 or 4 => [Read, AutoStart, Start, Stop, Reconnect, Restart, Operations, Announce, GameOperations],
            5 => [Read, Announce, GameOperations],
            6 or 7 => [Read],
            _ => []
        };
        var allowed = config[$"Permissions:{op.Role}"];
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

    public bool AllowsServiceGroup(Operator op, byte? group)
    {
        bool Allows(string? list) => list == null || group.HasValue && list.Split(',', StringSplitOptions.TrimEntries)
            .Any(s => byte.TryParse(s, out var value) && value == group);
        return Allows(config[$"ServiceGroups:Roles:{op.Role}"]) && Allows(config[$"ServiceGroups:Operators:{op.Id:D}"]);
    }

    public bool Can(Operator op, string? action)
    {
        var grants = Permissions(op);
        return action != null && grants.Contains(Read) && grants.Contains(action);
    }
}
