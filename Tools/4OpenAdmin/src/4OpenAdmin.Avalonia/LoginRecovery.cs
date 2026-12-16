using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FourOpen.Admin.Client;
using FourOpen.Admin.Client.Discovery;
using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Desktop;

public sealed partial class LoginViewModel
{
    internal Func<DiscoveredServer, RecoveryRequest, CancellationToken, Task<RecoveryReply>> RequestRecovery = OperatorAccess.RecoverAsync;
    private string? _ticket, _picture;
    private int _countdown;
    [ObservableProperty] private bool hasPicture, success;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LoginDefault))] private bool waiting;
    [ObservableProperty] private string pictureAnswer = "", countdownLabel = "";
    [ObservableProperty] private string recoveryCode = "", newPassword = "", confirmPassword = "", setupInfo = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LoginDefault))] private bool recovering;
    [ObservableProperty] private bool needsName, needsPassword, needsCode, needsNewPassword, showSupport;
    [ObservableProperty] private string recoveryTitle = "", instructions = "", nextText = "", codeLabel = "";
    private string _step = "", _helpOrigin = "";
    private bool _recoverAfterMfa;
    [ObservableProperty] private bool denseRecovery, sendMail, showSteps, accountStep, emailStep, passwordStep, helpStep, requested, completed;
    [ObservableProperty] private string accountMarker = "1", emailMarker = "2";

    [RelayCommand]
    private void LostFactor()
    {
        if (!WaitingForMfa) return;
        _recoverAfterMfa = true;
        _login?.Cancel();
    }

    private void ClearChallenge()
    {
        _countdown++;
        _picture = null;
        PictureAnswer = CountdownLabel = "";
        Waiting = HasPicture = false;
    }

    internal void Challenge(LoginChallenge error)
    {
        ClearChallenge();
        _picture = error.Picture;
        HasPicture = _picture != null;
        Message = HasPicture ? "Ověřte obrázek a zadejte heslo znovu." : "";
        if (error.WaitSeconds > 0) _ = Countdown(error.WaitSeconds, _countdown);
    }

    private async Task Countdown(int seconds, int generation)
    {
        long end = Environment.TickCount64 + seconds * 1000L;
        Waiting = true;
        while (generation == _countdown)
        {
            int left = (int)Math.Ceiling((end - Environment.TickCount64)/1000d);
            if (left <= 0) { ClearChallenge(); break; }
            CountdownLabel = $"Další pokus za {left/60:00}:{left%60:00}";
            await Task.Delay(500);
        }
    }

    [RelayCommand]
    private void Picture()
    {
        if (_verified is not { } server || _picture == null) return;
        try
        {
            var url = OperatorAccess.Picture(server,_picture);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch { Message = "Obrázek nelze otevřít. Požádejte o obnovení přístupu."; }
    }

    private void ClearRecovery()
    {
        _ticket = null;
        _step = Password = NewPassword = ConfirmPassword = RecoveryCode = SetupInfo = "";
        Recovering = false;
        Completed = Requested = HelpStep = ShowSteps = false;
    }

    [RelayCommand]
    private void Recovery(string step)
    {
        if (SigningIn || !Verified) return;
        if (step == "Help") _helpOrigin = _step;
        if (step == "Back") step = _step switch
        {
            "Help" => _helpOrigin,
            "Verify" => "Send",
            // The email code has already been consumed. Start a fresh request.
            "Password" => "Send",
            "Enroll" => "Backup",
            _ => ""
        };
        ClearRecovery();
        Message = Otp = PictureAnswer = "";
        if (step.Length > 0) SetStep(step);
    }

    private void SetStep(string step)
    {
        bool replacedFactor = _step == "Enroll";
        _step = step;
        AccountStep = step == "Send";
        EmailStep = step == "Verify";
        PasswordStep = step == "Password";
        ShowSteps = AccountStep || EmailStep || PasswordStep;
        AccountMarker = AccountStep ? "1" : "✓";
        EmailMarker = PasswordStep ? "✓" : "2";
        Completed = step is "Done" or "Requested";
        Requested = step == "Requested";
        HelpStep = step == "Help";
        SendMail = HelpStep || AccountStep;
        DenseRecovery = step is "Backup" or "Enroll";
        (RecoveryTitle, Instructions, NextText) = step switch
        {
            "Send" => ("Zapomenuté heslo","Pokud máte u účtu ověřený e-mail, pošleme vám na něj kód pro změnu hesla.","Odeslat kód"),
            "Verify" => ("Ověření e-mailu","Zadejte osmimístný kód z e-mailu. Kód platí 15 minut.","Ověřit kód"),
            "Password" => ("Nové heslo","Použijte alespoň 14 znaků. Změnou hesla ukončíte stávající relace.","Uložit nové heslo"),
            "Backup" => ("Obnovení přístupu","Použijte záložní kód nebo kód od správce.","Ověřit údaje"),
            "Enroll" => ("Nový druhý faktor","První řádek je klíč TOTP pro aplikaci. Deset záložních kódů uložte mimo počítač.","Aktivovat MFA"),
            "Help" => ("Pomoc správce","Správci pošleme žádost o obnovu přístupu k vašemu účtu.","Odeslat žádost"),
            "Requested" => ("Žádost přijata","Pokud je účet dostupný, správce uvidí vaši žádost. Až vám předá kód, zvolte Obnovit přístup.","Obnovit přístup"),
            "Done" when replacedFactor => ("Druhý faktor nastaven","Vyčkejte na další kód v ověřovací aplikaci a přihlaste se znovu.","Zpět k přihlášení"),
            _ => ("Heslo změněno","Přihlaste se novým heslem. Pokud používáte dvoufázové ověření, připravte si kód z aplikace.","Zpět k přihlášení")
        };
        CodeLabel = step switch { "Verify" => "Kód z e-mailu", "Enroll" => "Kód z aplikace", _ => "Záložní kód nebo kód správce" };
        NeedsName = step is "Send" or "Backup" or "Help";
        NeedsPassword = step == "Backup";
        NeedsCode = step is "Verify" or "Backup" or "Enroll";
        NeedsNewPassword = step == "Password";
        ShowSupport = step is "Backup" or "Verify" or "Send";
        Recovering = true;
    }

    [RelayCommand]
    private async Task ContinueRecovery()
    {
        if (!Recovering || SigningIn || _verified is not { } server) return;
        if (Completed) { Recovery(Requested ? "Backup" : "Back"); return; }
        if (string.IsNullOrWhiteSpace(OperatorName) || NeedsPassword && Password.Length == 0 ||
            NeedsCode && string.IsNullOrWhiteSpace(RecoveryCode)) { Message = "Vyplňte požadované údaje."; return; }
        if (NeedsNewPassword && (NewPassword.Length < 14 || NewPassword != ConfirmPassword))
        { Message = "Hesla se musí shodovat a mít alespoň 14 znaků."; return; }
        Message = "";
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _login = cts;
        SigningIn = true;
        try
        {
            var pending = RequestRecovery(server,new(_step, OperatorName.Trim(), RecoveryCode.Trim().ToUpperInvariant(),
                NeedsNewPassword ? NewPassword : Password, _ticket),cts.Token);
            NewPassword = ConfirmPassword = Password = RecoveryCode = "";
            var result = await pending;
            cts.Token.ThrowIfCancellationRequested();
            if (_verified != server) return;
            Unavailable = false;
            if (result.State is not ("Sent" or "Password" or "Enroll" or "Done"))
            {
                if (_step == "Enroll")
                {
                    ClearRecovery();
                    SetStep("Backup");
                    Message = "Aktivace se nezdařila. Začněte znovu s dalším původním kódem.";
                }
                else Message = "Údaje nelze ověřit. Zkontrolujte kód a jeho platnost.";
                return;
            }
            _ticket = result.Ticket;
            SetupInfo = result.PrivateValue ?? "";
            SetStep(result.State == "Sent" ? _step == "Help" ? "Requested" : "Verify" : result.State);
            if (_step == "Done") ClearChallenge();
        }
        catch (OperationCanceledException) { Message = "Požadavek byl zrušen."; }
        catch (ControlException ex) when (ex.Code == "RateLimited") { Message = "Příliš mnoho žádostí. Počkejte minutu."; }
        catch { Message = "Obnova není dostupná. Ověřte připojení a verzi Orchestratoru."; }
        finally { SigningIn = false; _login = null; }
    }
}
