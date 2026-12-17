namespace FourOpen.Admin.Desktop;

internal sealed record CommandOption(string Syntax, string Description, string? ExclusiveGroup = null)
{
    internal string Key { get; } = Syntax.Split(' ')[0];

    internal static readonly CommandOption Group = new("--group name", "Select a game group by name or number");
    internal static readonly CommandOption Interval = new("--interval 5s", "Display interval from 1s to 60s");
    internal static readonly CommandOption Problems = new("--problems", "Show services outside READY");
    internal static readonly CommandOption Compact = new("--compact", "Short view without graphs");
    internal static readonly CommandOption Players = new("--sort players", "Show the busiest services first");
    internal static readonly CommandOption History = new("--history 15m|1h", "Graph a service or system over 1 to 60 minutes");
    internal static readonly CommandOption Sort = new("--sort asc|desc", "Order measurements, missing values last");
    internal static readonly CommandOption Critical = new("--critical", "Failures and stops outside maintenance");
    internal static readonly CommandOption Pending = new("--pending", "Only pending operations", "state");
    internal static readonly CommandOption Failed = new("--failed", "Failed, degraded or unverified results", "state");
    internal static readonly CommandOption Last = new("--last n", "Limit the number of matching entries");
    internal static readonly CommandOption Since = new("--since 1h", "Limit to a period in minutes (m) or hours (h)");
    internal static readonly CommandOption Level = new("--level warn|error", "Filter severity, warn includes errors");
    internal static readonly CommandOption Find = new("--find \"text\"", "Match text in the event feed");
    internal static readonly CommandOption All = new("--all", "List visible commands with descriptions");
    internal static readonly CommandOption Sections = new("--sections", "List command sections");
    internal static readonly CommandOption Categories = new("--categories", "List categories by section");
    internal static readonly CommandOption Section = new("--section name", "Browse one command section");
    internal static readonly CommandOption Category = new("--category name", "Browse one category");
    internal static readonly CommandOption Search = new("--find \"text\"", "Search command names, descriptions and keywords");
}
