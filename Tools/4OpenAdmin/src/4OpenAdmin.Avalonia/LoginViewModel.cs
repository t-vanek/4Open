using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Admin.Client.Discovery;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed partial class LoginViewModel : ObservableObject
{
    internal delegate Task<IDesktopAdminSession> Authenticate(DiscoveredServer server, string user,
        string password, Func<CancellationToken, Task<string>> prompt, CancellationToken token);

    private readonly Func<IControlServerResolver> _resolver;
    private readonly Authenticate _authenticate;
    private DiscoveredServer? _verified;
    private bool _started;

    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource? _login;
    private TaskCompletionSource<string>? _answer;
    internal Func<IDesktopAdminSession, string, Task>? Connected { get; set; }
    public string Version => "4OpenAdmin " + typeof(LoginViewModel).Assembly.GetName().Version!.ToString(3);

    public LoginViewModel()
    {
        _resolver = () => new ControlServerResolver(DiscoveryOptions.Load());
        _authenticate = (server, user, password, prompt, ct) =>
            AsSession(NativeLogin.SignInInteractiveAsync(server, user, password, prompt, ct, _picture, PictureAnswer, ChooseNode, PreferredInstance?.Target));
    }

    private static async Task<IDesktopAdminSession> AsSession(Task<AdminSessionV2> pending) => await pending;

    internal LoginViewModel(Func<IControlServerResolver> resolver, Authenticate authenticate)
    {
        _resolver = resolver;
        _authenticate = authenticate;
    }

    [ObservableProperty] private string[] environments = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanDiscover))] private string? environmentName;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanDiscover))] private bool multipleEnvironments;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanDiscover)), NotifyPropertyChangedFor(nameof(Busy))]
    private bool signingIn;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Busy))] private bool waitingForMfa;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LoginDefault)), NotifyPropertyChangedFor(nameof(CredentialsVisible))] private bool mfaStep;
    public bool LoginDefault => Verified && !Recovering && !MfaStep && !Waiting && !ChoosingNode;
    public bool CredentialsVisible => !MfaStep && !ChoosingNode;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Busy)), NotifyPropertyChangedFor(nameof(LoginDefault)),
        NotifyPropertyChangedFor(nameof(CredentialsVisible))]
    private bool choosingNode;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasInstances))] private string[] nodeNames = [];
    public bool HasInstances => NodeNames.Length > 0;
    internal AgentChoice? PreferredInstance => _verified?.Instances.SingleOrDefault(n => n.Name == NodeName);
    [ObservableProperty] private string? nodeName;
    private TaskCompletionSource<string>? _nodeAnswer;

    internal async Task<AgentChoice> ChooseNode(IReadOnlyList<AgentChoice> nodes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        MfaStep = WaitingForMfa = false;
        _nodeAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        NodeNames = nodes.Select(n => n.Name).ToArray();
        NodeName = null;
        ChoosingNode = true;
        try
        {
            var name = await _nodeAnswer.Task.WaitAsync(token);
            return nodes.Single(n => n.Name == name);
        }
        finally
        {
            _nodeAnswer = null;
            ChoosingNode = false;
            NodeName = null;
            NodeNames = [];
        }
    }

    [RelayCommand]
    private void OpenNode()
    {
        if (NodeName is { } name && NodeNames.Contains(name))
        {
            Message = "";
            LoginStatus = "Otevírám instanci…";
            _nodeAnswer?.TrySetResult(name);
        }
        else Message = "Vyberte instanci ze seznamu.";
    }
    [ObservableProperty] private string endpoint = "";
    [ObservableProperty] private string message = "";
    public bool CanDiscover => !SigningIn && (!MultipleEnvironments || EnvironmentName != null);
    public bool Busy => SigningIn && !WaitingForMfa && !ChoosingNode;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Availability)), NotifyPropertyChangedFor(nameof(LoginDefault))]
    private bool verified;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Availability))]
    private bool checking;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Availability))]
    private bool unavailable;
    public string Availability => Checking ? "Připojuji se…" : Unavailable ? "Server je nedostupný" :
        Verified ? "Server je dostupný" : "Vyberte prostředí";

    // A background check can update the indicator, never replace the trusted login target.
    internal async Task CheckAvailabilityAsync()
    {
        if (_verified is not { } target || SigningIn || _stop.IsCancellationRequested) return;
        bool online;
        try
        {
            var result = await _resolver().DiscoverAsync(target.Name, _stop.Token);
            online = result.Server?.Issuer == target.Issuer;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
        catch { online = false; }
        if (ReferenceEquals(target, _verified) && !SigningIn) Unavailable = !online;
    }
    [ObservableProperty] private string operatorName = "";
    [ObservableProperty] private string password = "";
    [ObservableProperty] private string otp = "";
    [ObservableProperty] private string loginStatus = "Ověřuji server…";

    // A profile change always invalidates the target and any secrets typed for it.
    partial void OnEnvironmentNameChanged(string? value) => ResetTarget();

    private void ResetTarget()
    {
        ClearRecovery();
        ClearChallenge();
        _verified = null;
        NodeNames = [];
        NodeName = null;
        Verified = Unavailable = false;
        Endpoint = Password = Otp = OperatorName = "";
    }

    internal Task StartAsync()
    {
        if (_started) return Task.CompletedTask;
        _started = true;
        return DiscoverCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private async Task Discover()
    {
        if (SigningIn || _stop.IsCancellationRequested) return;
        SigningIn = true;
        ResetTarget();
        Message = "";
        Checking = true;
        LoginStatus = "Připojuji se…";
        using var login = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _login = login;
        try
        {
            var resolver = _resolver();
            var selected = EnvironmentName ?? resolver.DefaultProfile;
            if (!Environments.SequenceEqual(resolver.Profiles))
            {
                Environments = resolver.Profiles.ToArray();
                MultipleEnvironments = Environments.Length > 1;
            }
            EnvironmentName = Environments.FirstOrDefault(e => e.Equals(selected, StringComparison.OrdinalIgnoreCase));
            if (selected != null && EnvironmentName == null) throw new DiscoveryException(DiscoveryError.ProfileNotFound);
            var result = await resolver.DiscoverAsync(EnvironmentName, login.Token);
            login.Token.ThrowIfCancellationRequested();
            if (result.Server is not { } server)
            {
                LoginStatus = "Vyberte prostředí pro přihlášení.";
                return;
            }
            EnvironmentName = server.Name;
            _verified = server;
            NodeNames = server.Instances.Select(n => n.Name).ToArray();
            NodeName = NodeNames.Length == 1 ? NodeNames[0] : null;
            Endpoint = server.Issuer.GetLeftPart(UriPartial.Authority);
            Verified = true;
            LoginStatus = "Zadejte své uživatelské jméno a heslo.";
        }
        catch (OperationCanceledException) { Message = "Vyhledávání bylo zrušeno."; }
        catch (DiscoveryException ex)
        {
            Message = ex.Reason switch
            {
                DiscoveryError.Configuration => "Zkontrolujte soubor důvěryhodných profilů 4openadmin.profiles.json.",
                DiscoveryError.ProfileNotFound => "Vybrané prostředí už není v nastavení. Zkontrolujte profily.",
                DiscoveryError.Dns or DiscoveryError.NoService => "Službu se nepodařilo najít. Ověřte DNS a připojení k VPN.",
                DiscoveryError.Timeout => "Server neodpověděl včas. Zkontrolujte síť a VPN.",
                DiscoveryError.Tls => "Nelze ověřit certifikát HTTPS. Přihlášení bylo zastaveno.",
                DiscoveryError.UntrustedTarget or DiscoveryError.InvalidMetadata =>
                    "Server neodpovídá důvěryhodnému profilu. Přihlášení bylo zastaveno.",
                _ => "Server není dostupný. Zkontrolujte připojení a nastavení prostředí."
            };
        }
        catch { Message = "Nepodařilo se ověřit server. Zkontrolujte síť a konfiguraci."; }
        finally
        {
            Checking = false;
            if (Message.Length > 0) { Unavailable = true; LoginStatus = "Připojení se nezdařilo."; }
            SigningIn = false;
            _login = null;
        }
    }

    [RelayCommand]
    private void ChangeEnvironment()
    {
        if (SigningIn) return;
        ResetTarget();
        Message = "";
        LoginStatus = "Vyberte prostředí pro přihlášení.";
    }

    [RelayCommand]
    private async Task Login()
    {
        if (SigningIn || Recovering || Waiting || _stop.IsCancellationRequested || _verified is not { } server) return;
        if (server.Instances.Count != 0 && PreferredInstance == null)
        {
            Message = "Vyberte instanci.";
            return;
        }
        if (HasPicture && (PictureAnswer.Length != 6 || !PictureAnswer.All(char.IsAsciiDigit)))
        {
            Message = "Otevřete kontrolní obrázek a opište šest číslic.";
            return;
        }
        if (string.IsNullOrWhiteSpace(OperatorName) || string.IsNullOrEmpty(Password))
        {
            Message = string.IsNullOrWhiteSpace(OperatorName) ? "Zadejte uživatelské jméno." : "Zadejte heslo.";
            return;
        }
        SigningIn = true;
        Message = "";
        LoginStatus = "Ověřuji přihlášení…";
        using var login = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _login = login;
        try
        {
            var pending = _authenticate(server, OperatorName.Trim(), Password, Prompt, login.Token);
            Password = Otp = "";
            ClearChallenge();
            var session = await pending;
            if (login.IsCancellationRequested || _verified != server)
            {
                await session.DisposeAsync();
                return;
            }
            try
            {
                if (Connected == null) throw new InvalidOperationException();
                Success = true;
                if (LoginWindow.Motion) await Task.Delay(260, login.Token);
                login.Token.ThrowIfCancellationRequested();
                await Connected(session, Endpoint);
                OperatorName = "";
            }
            catch { await session.DisposeAsync(); throw; }
        }
        catch (OperationCanceledException)
        {
            Message = login.IsCancellationRequested ? "Přihlášení bylo zrušeno." : "Čas pro přihlášení vypršel.";
        }
        catch (LoginChallenge challenge)
        {
            Unavailable = false;
            Challenge(challenge);
        }
        catch (ControlException ex)
        {
            Unavailable = ex.Code is "Unavailable" or "Disconnected";
            Message = ex.Code switch
            {
                "AlreadyLoggedIn" => "Tuto relaci již máte otevřenou. Použijte původní okno nebo se v něm odhlaste.",
                "Forbidden" => "K tomuto prostředí nebo k vybrané instanci nemáte přístup.",
                "InvalidCredentials" => _answer == null ? "Ověření se nezdařilo. Zkontrolujte jméno a heslo."
                    : "Kód je neplatný nebo vypršel. Přihlaste se znovu.",
                "RateLimited" => "Příliš mnoho pokusů. Počkejte chvíli a zkuste to znovu.",
                "NativeLoginUnavailable" => "Tento server nepodporuje přihlášení z aplikace. Aktualizujte Orchestrator.",
                _ => "Server přihlášení nepotvrdil. Ověřte dostupnost služby."
            };
        }
        catch { Unavailable = true; Message = "Přihlášení se nezdařilo. Zkontrolujte připojení a certifikát serveru."; }
        finally
        {
            Password = Otp = "";
            Success = false;
            _answer = null;
            WaitingForMfa = MfaStep = false;
            LoginStatus = "Zadejte své uživatelské jméno a heslo.";
            SigningIn = false;
            _login = null;
            if (_recoverAfterMfa)
            {
                _recoverAfterMfa = false;
                if (!_stop.IsCancellationRequested) Recovery("Backup");
            }
        }
    }

    private async Task<string> Prompt(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LoginStatus = "Na ověření máte 90 sekund.";
        MfaStep = WaitingForMfa = true;
        return await _answer.Task.WaitAsync(token);
    }

    [RelayCommand]
    private void SubmitCode()
    {
        if (!WaitingForMfa || _answer == null) return;
        if (Otp is not { Length: 6 } || !Otp.All(char.IsAsciiDigit))
        {
            Message = "Zadejte šest číslic.";
            return;
        }
        var code = Otp;
        Otp = Message = "";
        WaitingForMfa = false;
        LoginStatus = "Ověřuji kód…";
        _answer.TrySetResult(code);
    }

    [RelayCommand] private void CancelLogin() => _login?.Cancel();

    internal void Close()
    {
        _stop.Cancel();
        ResetTarget();
    }
}
