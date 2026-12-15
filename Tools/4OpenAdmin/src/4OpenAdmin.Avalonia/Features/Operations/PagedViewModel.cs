using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;

namespace FourOpen.Admin.Desktop;

public abstract partial class PagedViewModel : ObservableObject
{
    private CancellationTokenSource? _request;
    private DateTimeOffset _until;
    private long _generation;
    protected IDesktopAdminSession? Session { get; private set; }
    [ObservableProperty] private bool loading, searchable;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RefreshLabel))] private bool filtersChanged;
    public string RefreshLabel => FiltersChanged ? "Použít filtry" : "Obnovit";

    protected void FiltersEdited()
    {
        Reset();
        FiltersChanged = Session != null && Searchable;
        if (FiltersChanged) Notice = "Filtry změněny. Pro načtení výsledků zvolte Použít filtry.";
    }
    [ObservableProperty] private string notice = "", endDate = "";
    [ObservableProperty] private int period;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNext))] private string? continuation;
    public bool HasNext => Continuation != null;
    public string[] Periods { get; } = ["24 hodin", "7 dní", "31 dní"];
    partial void OnEndDateChanged(string value) => FiltersEdited();
    partial void OnPeriodChanged(int value) => FiltersEdited();

    internal bool Bind(IDesktopAdminSession? session, bool searchable)
    {
        if (session == Session && (session?.Generation ?? 0) == _generation && Searchable == searchable) return false;
        Session = session;
        _generation = session?.Generation ?? 0;
        Searchable = searchable;
        Reset();
        if (session == null)
        {
            Period = 0;
            EndDate = "";
            ClearFilters();
        }
        return true;
    }

    protected abstract void ClearFilters();
    protected abstract void ClearRows();

    protected void Reset()
    {
        Cancel();
        FiltersChanged = false;
        Continuation = null;
        Notice = "";
        ClearRows();
    }

    protected void Cancel()
    {
        var request = _request;
        _request = null;
        request?.Cancel();
        Loading = false;
    }

    // Only the latest request for this authenticated generation may publish a result.
    protected async Task Read(Func<IDesktopAdminSession, CancellationToken, Task<Action>> query)
    {
        Cancel();
        if (Session is not { } session) return;
        using var request = new CancellationTokenSource();
        _request = request;
        Loading = true;
        Notice = "";
        bool Current() => _request == request && session.Generation == _generation && !session.Completion.IsCompleted;
        try
        {
            var apply = await query(session, request.Token);
            if (Current()) apply();
        }
        catch (Exception ex)
        {
            if (Current())
            {
                if (ex is ControlException { Code: "Forbidden" }) Reset();
                Notice = ex switch
                {
                    ControlException { Code: "Forbidden" } => "Chybí oprávnění ke čtení.",
                    ControlException { Code: "NotFound" } => "Operace nebyla nalezena.",
                    ControlException { Code: "InvalidCursor" } => "Platnost stránky skončila. Obnovte seznam.",
                    ControlException { Code: "InvalidRequest" } => "Zkontrolujte filtry dotazu.",
                    _ => "Načtení se nezdařilo. Zkuste to znovu."
                };
            }
        }
        finally
        {
            if (_request == request) { _request = null; Loading = false; }
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task Refresh()
    {
        Reset();
        if (Session == null) return Task.CompletedTask;
        _until = Session.ReadMonitoring().ServerNow.ToUniversalTime();
        if (!string.IsNullOrWhiteSpace(EndDate))
        {
            if (!DateOnly.TryParseExact(EndDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var end) || end.Year is 1 or 9999)
            {
                Notice = "Poslední den zadejte ve formátu RRRR-MM-DD (UTC).";
                return Task.CompletedTask;
            }
            _until = end.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        }
        return Fetch();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task Next() => HasNext ? Fetch() : Task.CompletedTask;
    private Task Fetch() => Fetch(_until.AddDays(Period switch { 1 => -7, 2 => -31, _ => -1 }), _until);
    protected abstract Task Fetch(DateTimeOffset from, DateTimeOffset until);
}
