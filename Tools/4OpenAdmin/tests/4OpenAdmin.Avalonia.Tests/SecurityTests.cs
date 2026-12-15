using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using FourOpen.Admin.Client;
using FourOpen.Control.Contracts.V2;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [AvaloniaFact]
    public async Task RecoveryClearsCredentialsAndOnlyReturnsToLogin()
    {
        var vm = new LoginViewModel(()=>new FakeResolver(),(_,_,_,_,_)=>throw new InvalidOperationException());
        vm.RequestRecovery = (_,q,_) => Task.FromResult(q.Action switch
        {
            "Send" => new RecoveryReply("Sent"),
            "Verify" => new RecoveryReply("Password","ticket"),
            "Password" when q.Ticket=="ticket" => new RecoveryReply("Done"),
            _ => throw new InvalidOperationException()
        });
        var w = new LoginWindow(vm);
        w.Show();
        vm.OperatorName="operator.demo";
        vm.Password="sample";
        vm.RecoveryCommand.Execute("Send");
        Assert.Empty(vm.Password);
        Render(w,"recovery-start");
        await vm.ContinueRecoveryCommand.ExecuteAsync(null);
        vm.RecoveryCode="01234567";
        Assert.True(vm.NeedsCode);
        await vm.ContinueRecoveryCommand.ExecuteAsync(null);
        Assert.True(vm.NeedsNewPassword);
        Assert.Empty(vm.RecoveryCode);
        Render(w,"recovery-password");
        vm.NewPassword=vm.ConfirmPassword="a new sample password";
        await vm.ContinueRecoveryCommand.ExecuteAsync(null);
        Assert.Empty(vm.NewPassword);
        Assert.Empty(vm.ConfirmPassword);
        await vm.ContinueRecoveryCommand.ExecuteAsync(null);
        Assert.False(vm.Recovering);
        vm.RecoveryCommand.Execute("Backup");
        w.Width=460; w.Height=540;
        Render(w,"recovery-compact");
        vm.RecoveryCommand.Execute("Back");
        vm.Challenge(new(new string('F',32),0));
        Assert.True(vm.HasPicture);
        Render(w,"login-captcha");
        vm.Challenge(new(null,60));
        Assert.True(vm.Waiting);
        Assert.False(vm.HasPicture);
        Render(w,"login-locked");
        w.Close();
        Assert.False(vm.Waiting);
    }
}
