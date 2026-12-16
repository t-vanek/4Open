using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

internal static class AutomationText
{
    internal static string State(AgentAutomation rule) =>
        !rule.Recovery ? "Vypnutá" : rule.Maintenance ? "Pozastavená" : "Zapnutá";

    internal static string Describe(AgentAutomation rule) => rule switch
    {
        { Hold: "ReviewRequired" } => "Zásahy čekají na kontrolu předchozí operace správcem.",
        { Maintenance: true, Recovery: true } => "Údržba · automatická obnova je pozastavená.",
        { Maintenance: true } => "Údržba · automatická obnova je vypnutá.",
        { Recovery: false } => "Automatická obnova je vypnutá.",
        { Hold: "World" } => "Obnova čeká na dostupný World mimo údržbu.",
        { Hold: "Confirming" } => "Agent ověřuje, že je služba stále zastavená.",
        { Hold: "Authorization" } => "Obnova nemá platné pověření. Ověřte přístup a znovu ji povolte.",
        { Hold: "Cooldown", RetryUtc: { } at } => $"Opakované výpadky · další pokus nejdříve v {at.ToLocalTime():HH:mm:ss}.",
        { Hold: "Waiting" } => "Obnova čeká na dokončení jiného zásahu.",
        { Hold: "Starting" } => "Probíhá automatické spuštění služby.",
        { Hold: "Unverified" } => "Obnova čeká na ověření stavu služby.",
        _ => "Automatická obnova je zapnutá."
    };
}
