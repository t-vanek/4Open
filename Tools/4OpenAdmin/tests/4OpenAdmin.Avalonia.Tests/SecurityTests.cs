using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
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

    private sealed class SecuritySession : FakeSession, IOperatorSecurity
    {
        public bool SupportsSecurity => true;
        public Guid Id { get; }=Guid.NewGuid();
        public Task<SecurityPage> SecurityAsync(SecurityQuery request,CancellationToken token=default) =>
            Task.FromResult(new SecurityPage(Id,true,[
                new(Id,"OPERATOR.DEMO",1,true,true,true,true,1797113700,0,0,10,false),
                new(Guid.NewGuid(),"SUPPORT",4,true,false,false,false,1797113300,0,2,0,true)
            ],[],new(),request.Action=="Setup" ? "example" : null));
    }
    [AvaloniaFact]
    public async Task SecurityPanelSeparatesPersonalAndAdminActions()
    {
        var vm=new Workspace();
        var w=new ModuleTestWindow(vm){Width=860,Height=650};
        w.Show();
        await vm.Attach(new SecuritySession());
        vm.Page=5;
        await vm.Security.RefreshCommand.ExecutionTask!;
        Assert.True(vm.Security.Admin);
        Assert.DoesNotContain(vm.Security.Actions,x=>x.Id=="Block");
        Render(w,"security-compact");
        vm.Security.Selected=vm.Security.Users.Last();
        Assert.Contains(vm.Security.Actions,x=>x.Id=="Assist");
        vm.Security.Password="sample";
        vm.Page=0;
        Assert.Empty(vm.Security.Password);
        vm.Page=5;
        w.Width=1260; w.Height=820;
        Render(w,"security-wide");
        await vm.Close();
        w.Close();
    }
}
