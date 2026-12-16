using CommunityToolkit.Mvvm.ComponentModel;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed record AuditRow(DateTimeOffset Time, Guid? Operator, string Action, string Outcome, Guid? Request, Guid? Operation)
{
    private string ActionLabel
    {
        get
        {
            var fields = Action.Split('/');
            string service = fields.Length > 1 && uint.TryParse(fields[1], out uint id) ? $" #{id}" : "";
            return fields[0] switch
            {
                "Stop" => "Zastavit službu" + service, "Start" => "Spustit službu" + service,
                "Restart" => "Restartovat službu" + service,
                "RestartPolicy" => "Automatický restart" + service, "Reconnect" => "Obnovit spojení" + service,
                "AutoStart" => "Změna AutoStartu", "ExecuteServiceAction" => "Potvrzení zásahu",
                "PreviewServiceAction" => "Náhled zásahu", "PreviewAnnouncement" => "Náhled oznámení",
                "SendAnnouncement" => "Odeslat oznámení", "FindItems" => "Vyhledat předměty",
                "ListMyServiceActions" => "Historie zásahů", "SearchAudit" => "Vyhledání v auditu",
                "GetServiceActionReport" => "Detail zásahu", _ => Action
            };
        }
    }

    private string Result => Outcome switch
    {
        "Handled" => "Požadavek zpracován", "RestartNotPersisted" => "Restart se neuložil",
        "Forbidden" => "Chybí oprávnění", "PlanExpired" => "Platnost plánu skončila",
        "InvalidRequest" => "Neplatný požadavek", "Busy" => "Služba je zaneprázdněná",
        _ => HistoryRow.Describe(Outcome)
    };
    public string Summary => $"{ActionLabel}   ·   {Result}";
    public string Context => $"{Time.ToLocalTime():dd.MM.yyyy HH:mm:ss}   ·   Operátor {Short(Operator)}" +
        (Operation == null ? "" : $"   ·   Operace {Short(Operation)}");
    private static string Short(Guid? id) => id.HasValue ? id.Value.ToString("N")[..8] : "—";
    public string Identifiers => $"Akce   {Action}\nVýsledek   {Outcome}\nOperátor   {Operator?.ToString() ?? "—"}\nOperace    {Operation?.ToString() ?? "—"}\nPožadavek   {Request?.ToString() ?? "—"}";
}

public sealed partial class AuditViewModel : PagedViewModel
{
    [ObservableProperty] private string actor = "", operation = "", method = "", outcome = "";
    [ObservableProperty] private AuditRow[] rows = [];
    partial void OnActorChanged(string value) => FiltersEdited();
    partial void OnOperationChanged(string value) => FiltersEdited();
    partial void OnMethodChanged(string value) => FiltersEdited();
    partial void OnOutcomeChanged(string value) => FiltersEdited();
    protected override void ClearFilters() => Actor = Operation = Method = Outcome = "";
    protected override void ClearRows() => Rows = [];

    protected override Task Fetch(DateTimeOffset from, DateTimeOffset until)
    {
        if (Session is not IAuditReader api) return Task.CompletedTask;
        if (!Searchable) return Read(async (_, token) =>
        {
            var page = await api.GetAuditAsync(100, token);
            return () =>
            {
                Rows = page.Entries.Select(x => new AuditRow(DateTime.SpecifyKind(x.OccurredUtc, DateTimeKind.Utc),
                    x.OperatorId, x.Action, x.Outcome, x.RequestId, x.OperationId)).ToArray();
                Notice = "Starší Orchestrator • posledních 100 událostí bez filtrů";
            };
        });

        Guid actor = default, operation = default;
        if (Actor.Trim() != "" && (!Guid.TryParse(Actor, out actor) || actor == Guid.Empty) ||
            Operation.Trim() != "" && (!Guid.TryParse(Operation, out operation) || operation == Guid.Empty || actor == Guid.Empty))
        {
            Notice = "Zadejte platná ID. K operaci je potřeba i ID operátora.";
            return Task.CompletedTask;
        }
        var query = new AuditSearchQuery(Guid.NewGuid(), from, until, actor == default ? null : actor,
            operation == default ? null : operation, Method.Trim() == "" ? null : Method.Trim(),
            Outcome.Trim() == "" ? null : Outcome.Trim(), Continuation: Continuation);
        return Read(async (_, token) =>
        {
            var page = await api.SearchAuditAsync(query, token);
            return () =>
            {
                Rows = page.Items.Select(x => new AuditRow(x.OccurredUtc, x.OperatorId, x.Action, x.Outcome,
                    x.RequestId, x.OperationId)).ToArray();
                Continuation = page.Continuation;
                if (Rows.Length == 0) Notice = "Žádné odpovídající události.";
            };
        });
    }
}
