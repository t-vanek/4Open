using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed record SecurityAction(string Id, string Title, string Hint)
{
    public override string ToString() => Title;
}
public sealed record SecurityUser(OperatorInfo User)
{
    internal static string Date(long utc) => utc == 0 ? "—" : DateTimeOffset.FromUnixTimeSeconds(utc).ToLocalTime().ToString("dd.MM.yy HH:mm:ss");
    public bool Locked => User.BlockedUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public string Name => User.Login;
    public string Status => !User.Enabled ? "Pozastaveno" : Locked ? "Dočasná blokace" : User.Online ? "Online" : "Offline";
    public string Label => $"Role {User.Role}  ·  {Status}" + (User.NeedsHelp ? "  ·  Žádost" : "");
    public string Details => $"Poslední přihlášení  {Date(User.LastLogin)}\n" +
        $"E-mail  {(User.EmailVerified ? "ověřen" : "neověřen")}   ·   MFA  {(User.Mfa ? "aktivní" : "vypnuto")}   ·   Záložní kódy  {User.CodesLeft}" +
        $"\nNeúspěšné pokusy  {User.Failures}" + (Locked ? $"   ·   Do {Date(User.BlockedUntil)}" : "");
}

public sealed partial class SecurityPanel : ObservableObject
{
    private IOperatorSecurity? _session;
    private SecurityPage? _page;
    private int _generation;
    private SessionContext _context;
    private bool _visible;
    [ObservableProperty] private bool online, current;
    [ObservableProperty] private bool supported, admin, busy, showReason, showValue, showAuth, showPolicy, showOtp, showEvents;
    [ObservableProperty] private string status = "", password = "", otp = "", reason = "", value = "", secret = "", valueLabel = "";
    [ObservableProperty] private string[] events = [];
    [ObservableProperty] private SecurityUser[] users = [];
    [ObservableProperty] private SecurityUser? selected;
    [ObservableProperty] private SecurityAction[] actions = [];
    [ObservableProperty] private SecurityAction? action;
    [ObservableProperty] private int filter;
    [ObservableProperty] private decimal captcha = 3, threshold = 5, window = 15, first = 1, second = 5, third = 15, maximum = 60;
    public string[] Filters => Admin ? ["Všichni operátoři","Aktivní relace","Blokované účty","Žádosti o obnovu","Můj účet"] : ["Můj účet"];

    public void Attach(IOperatorSecurity? session)
    {
        _generation++;
        _session = session;
        _context = default;
        _visible = Online = Current = false;
        Supported = session?.SupportsSecurity == true;
        _page = null;
        Selected = null;
        Users = [];
        Events = [];
        Status = "";
        Admin = Busy = ShowEvents = false;
        Filter = 0;
        ClearPrivate();
    }

    internal void Synchronize(SessionContext context, bool visible)
    {
        var supported = context.DataIsFresh ? _session?.SupportsSecurity == true : Supported;
        if (_context == context && visible == _visible && Supported == supported) return;
        // A previous read or write may still finish. Never display its result on another page or connection.
        _generation++;
        _context = context;
        _visible = visible;
        Supported = supported;
        Busy = Current = false;
        Online = visible && supported && context.DataIsFresh;
        ClearPrivate();
        if (!supported)
        {
            _page = null;
            Selected = null;
            Users = [];
            Events = [];
            Admin = ShowEvents = false;
        }
        Status = Online ? "" : "Údaje nejsou aktuální. Po obnovení spojení se seznam načte znovu.";
        if (Online) RefreshCommand.Execute(null);
    }

    private bool CanRead() => Online && _session is IDesktopAdminSession session && _context.IsCurrent(session);

    public void ClearPrivate()
    {
        Password = Otp = Value = Secret = Reason = "";
    }

    partial void OnFilterChanged(int value) => FilterUsers(null);
    partial void OnAdminChanged(bool value) => OnPropertyChanged(nameof(Filters));
    private void FilterUsers(Guid? prefer)
    {
        if (_page == null) return;
        Users = _page.Operators.Select(x=>new SecurityUser(x)).Where(x=>Filter switch
        {
            1 => x.User.Online, 2 => x.Locked || !x.User.Enabled, 3 => x.User.NeedsHelp, 4 => x.User.Id == _page.Self, _ => true
        }).ToArray();
        Selected = Users.FirstOrDefault(x=>x.User.Id == (prefer ?? _page.Self)) ?? Users.FirstOrDefault();
    }

    partial void OnSelectedChanged(SecurityUser? value)
    {
        ClearPrivate();
        var list = new List<SecurityAction>();
        if (value != null && value.User.Id == _page?.Self)
        {
            list.Add(new("Email","Ověřit nový e-mail","Zadejte adresu pro obnovu. Na tuto adresu odešleme kód."));
            list.Add(new("ConfirmEmail","Potvrdit adresu","Opište osm číslic z e-mailu do 15 minut."));
            list.Add(new("Setup","Nastavit MFA a záložní kódy","Po ověření dostanete nový klíč TOTP a deset kódů. Uložte je a pak zvolte Aktivovat MFA."));
            list.Add(new("Activate","Aktivovat MFA","Zadejte kód z nové aplikace do 10 minut. Aktivace ukončí relaci a zruší původní kódy."));
            if (Admin) list.Add(new("Policy","Bezpečnostní politika","Pravidla platí pro všechny operátory. Doby blokace se zadávají v minutách."));
        }
        else if (Admin && value != null)
        {
            if (value.User.Enabled)
            {
                list.Add(new("Unlock","Zrušit dočasnou blokaci","Vymaže počítadlo chybných pokusů a dobu čekání."));
                list.Add(new("Revoke","Ukončit relace","Zneplatní přístupové i obnovovací tokeny operátora."));
                if (value.User.NeedsHelp) list.Add(new("Assist","Schválit obnovu","Nejprve nezávisle ověřte totožnost člověka. Jednorázový kód předejte bezpečným kanálem."));
                list.Add(new("Block","Pozastavit přístup","Ukončí relace a zakáže přihlášení až do ručního povolení."));
            }
            else list.Add(new("Enable","Povolit přístup","Zruší správní blokaci. Čekání po chybných pokusech zůstane v platnosti."));
        }
        Actions = list.ToArray();
        Action = Actions.FirstOrDefault();
    }

    partial void OnActionChanged(SecurityAction? value)
    {
        ClearPrivate();
        ShowPolicy = value?.Id == "Policy";
        ShowReason = ShowPolicy || Selected?.User.Id != _page?.Self;
        ShowValue = value?.Id is "Email" or "ConfirmEmail" or "Activate";
        ShowAuth = value?.Id is not ("ConfirmEmail" or "Activate");
        ShowOtp = ShowAuth && _page?.Operators.Any(a=>a.Id==_page.Self && a.Mfa)==true;
        ValueLabel = value?.Id switch { "Email" => "E-mail pro obnovu", "Activate" => "Kód nové aplikace", _ => "Kód z e-mailu" };
    }

    [RelayCommand] private Task Refresh() => Send(new(Guid.NewGuid()));
    [RelayCommand] private Task Apply()
    {
        if (!Current || !CanRead() || Selected == null || Action == null) return Task.CompletedTask;
        if (ShowReason && Reason.Trim().Length < 5) { Status = "Uveďte důvod zásahu alespoň pěti znaky."; return Task.CompletedTask; }
        if (ShowAuth && (Password.Length == 0 || ShowOtp && Otp.Length != 6)) { Status = "Potvrďte své přihlašovací údaje."; return Task.CompletedTask; }
        return Send(new(Guid.NewGuid(),Action.Id,Selected.User.Id,Reason,Password,Otp,Value.Trim(), ShowPolicy ?
            new((int)Captcha,(int)Threshold,(int)Window,(int)First,(int)Second,(int)Third,(int)Maximum) : null));
    }
    [RelayCommand] private void ToggleEvents() { ClearPrivate(); ShowEvents = !ShowEvents; }
    [RelayCommand] private void HideSecret() => Secret = "";

    private async Task Send(SecurityQuery q)
    {
        if (Busy || !CanRead() || _session is not { SupportsSecurity:true } session) return;
        int gen = _generation;
        if (q.Action == "List") Current = false;
        Busy = true;
        Status = "Ověřuji…";
        Password = Otp = Secret = "";
        var id = Selected?.User.Id;
        try
        {
            var page = await session.SecurityAsync(q);
            if (gen != _generation || !CanRead()) return;
            _page = page with { PrivateValue = null };
            var initial = Admin != page.Admin;
            Admin = page.Admin;
            if (initial) Filter = 0;
            var p = page.Policy;
            (Captcha,Threshold,Window,First,Second,Third,Maximum) =
                (p.CaptchaAfter,p.LockAfter,p.WindowMinutes,p.FirstMinutes,p.SecondMinutes,p.ThirdMinutes,p.MaxMinutes);
            FilterUsers(id);
            Events = page.Events.Select(e=>SecurityUser.Date(e.Time)+"  ·  "+
                (page.Operators.FirstOrDefault(x=>x.Id==e.Actor)?.Login ?? "—")+"  ·  "+e.Action+"  ·  "+e.Result).ToArray();
            ClearPrivate();
            if (q.Action == "Email") Action = Actions.FirstOrDefault(x=>x.Id=="ConfirmEmail");
            if (q.Action == "Setup") Action = Actions.FirstOrDefault(x=>x.Id=="Activate");
            Current = true;
            Secret = page.PrivateValue ?? "";
            Status = q.Action switch
            {
                "List" => "Aktualizováno " + DateTime.Now.ToString("HH:mm:ss"),
                "Setup" => "První řádek je klíč TOTP. Uložte i všech deset záložních kódů.",
                "Assist" => "Jednorázový kód platí 15 minut. Při dalším načtení zmizí.",
                "Email" => "Ověřovací kód je ve frontě k odeslání.",
                "Activate" => "MFA aktivováno. Přihlaste se znovu.",
                _ => "Změna byla uložena."
            };
        }
        catch (Exception ex) when (gen == _generation)
        {
            Status = (ex as ControlException)?.Code switch
            {
                "InvalidEmail" => "Ověřte adresu. Mezi odesláními vyčkejte minutu.",
                "InvalidCredentials" => "Ověření se nezdařilo. Zkontrolujte heslo a případný nový kód MFA.",
                "InvalidPolicy" => "Ověřte pořadí limitů a délky blokací.",
                "InvalidCode" when q.Action == "Activate" => "Aktivace se nezdařila. Znovu zvolte Nastavit MFA a záložní kódy.",
                "Expired" or "InvalidCode" => "Kód je chybný nebo vypršel.",
                "RateLimited" => "Účet je dočasně blokován.",
                _ => "Server požadavek nepotvrdil. Obnovte seznam a ověřte stav."
            };
        }
        catch (Exception) when (gen != _generation) { }
        finally { if (gen == _generation) Busy = false; }
    }
}
