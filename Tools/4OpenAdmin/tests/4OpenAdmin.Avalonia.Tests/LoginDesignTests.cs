using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Headless.XUnit;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [AvaloniaFact]
    public async Task LoginDesignKeepsActionsAlignedAndReturnsFromHelp()
    {
        var vm = new LoginViewModel(() => new FakeResolver(), (_, _, _, _, _) => throw new InvalidOperationException());
        vm.RequestRecovery = (_, q, _) => Task.FromResult(q.Action switch
        {
            "Send" or "Help" => new RecoveryReply("Sent"),
            "Verify" => new RecoveryReply("Password", "example"),
            "Password" => new RecoveryReply("Done"),
            _ => throw new InvalidOperationException()
        });
        var w = new LoginWindow(vm);
        w.Show();
        void Check(string name, string first, string second)
        {
            Render(w, name);
            var theme = w.FindControl<Button>("ThemeSwitch")!;
            Assert.Equal(w.FindControl<Grid>("Pane")!.Bounds.Width / 2, theme.Bounds.Center.X, 1);
            var primary = w.FindControl<Button>(first)!;
            var secondary = w.FindControl<Button>(second)!;
            Assert.True(primary.IsEffectivelyVisible && secondary.IsEffectivelyVisible);
            Assert.Equal(382, primary.Bounds.Width);
            Assert.Equal(primary.Bounds.Width, secondary.Bounds.Width);
            var scroll = w.FindControl<ScrollViewer>("FormScroll")!;
            Assert.True(scroll.Extent.Height <= scroll.Viewport.Height + 1, name);
        }
        try
        {
            Assert.Equal("Server je dostupný", vm.Availability);
            vm.Unavailable = true;
            Assert.Equal("Server je nedostupný", vm.Availability);
            await vm.CheckAvailabilityAsync();
            Assert.False(vm.Unavailable);
            w.RequestedThemeVariant = ThemeVariant.Light;
            Check("login-light", "SubmitLogin", "RestoreAccess");
            w.RequestedThemeVariant = ThemeVariant.Dark;
            w.Width = 460;
            w.Height = 540;
            Check("login-mini", "SubmitLogin", "RestoreAccess");
            vm.OperatorName = "operator.demo";
            vm.RecoveryCommand.Execute("Send");
            Check("forgot-mini", "ContinueRecovery", "Support");
            Press(w, PhysicalKey.Enter);
            Assert.True(vm.EmailStep);
            Check("email-mini", "ContinueRecovery", "Support");
            vm.RecoveryCode = "12345678";
            vm.RecoveryCommand.Execute("Help");
            Assert.Empty(vm.RecoveryCode);
            Render(w, "help-mini");
            Press(w, PhysicalKey.Escape);
            Assert.True(vm.EmailStep);
            vm.RecoveryCode = "12345678";
            await vm.ContinueRecoveryCommand.ExecuteAsync(null);
            Render(w, "password-mini");
            vm.NewPassword = vm.ConfirmPassword = "another example passphrase";
            await vm.ContinueRecoveryCommand.ExecuteAsync(null);
            Assert.True(vm.Completed);
            Render(w, "password-done");
            await vm.ContinueRecoveryCommand.ExecuteAsync(null);
            Check("restored-login", "SubmitLogin", "RestoreAccess");
        }
        finally { w.Close(); }
    }

    [AvaloniaFact]
    public async Task LoginDesignLostFactorCancelsLoginAndClearsSetupAfterEnrollment()
    {
        var vm = new LoginViewModel(() => new FakeResolver(), async (_, _, _, prompt, token) =>
        {
            await prompt(token);
            throw new InvalidOperationException();
        });
        vm.RequestRecovery = (_, q, _) => Task.FromResult(q.Action switch
        {
            "Help" => new RecoveryReply("Sent"),
            "Backup" => new RecoveryReply("Enroll", "ticket", "DEMO\n" + string.Join("\n", Enumerable.Range(1,10).Select(n => $"SAMPLE-{n:00}"))),
            "Enroll" when q.Ticket == "ticket" => new RecoveryReply("Done"),
            _ => throw new InvalidOperationException()
        });
        var w = new LoginWindow(vm);
        w.Show();
        try
        {
            vm.OperatorName = "operator.demo";
            vm.Password = "sample";
            var pending = vm.LoginCommand.ExecuteAsync(null);
            vm.Otp = "123";
            vm.LostFactorCommand.Execute(null);
            await pending;
            Assert.Empty(vm.Otp);
            Assert.Empty(vm.Password);
            Assert.True(vm.NeedsPassword);
            Render(w, "backup");
            vm.RecoveryCommand.Execute("Help");
            Render(w, "help");
            vm.RecoveryCommand.Execute("Back");
            Assert.True(vm.NeedsPassword);
            vm.RecoveryCommand.Execute("Help");
            await vm.ContinueRecoveryCommand.ExecuteAsync(null);
            Assert.True(vm.Requested);
            Render(w, "requested");
            await vm.ContinueRecoveryCommand.ExecuteAsync(null);
            w.Width = 460;
            w.Height = 540;
            Render(w, "backup-mini");
            var scroll = w.FindControl<ScrollViewer>("FormScroll")!;
            Assert.True(scroll.Extent.Height <= scroll.Viewport.Height + 1);
            vm.Password = "sample";
            vm.RecoveryCode = "DEMO";
            await vm.ContinueRecoveryCommand.ExecuteAsync(null);
            Assert.NotEmpty(vm.SetupInfo);
            Render(w, "enroll-mini");
            Assert.True(scroll.Extent.Height <= scroll.Viewport.Height + 1);
            w.Width = 960;
            w.Height = 620;
            Render(w, "enroll");
            Assert.True(scroll.Extent.Height <= scroll.Viewport.Height + 1);
            vm.RecoveryCode = "123456";
            await vm.ContinueRecoveryCommand.ExecuteAsync(null);
            Assert.True(vm.Completed);
            Assert.Empty(vm.SetupInfo);
            Assert.Empty(vm.RecoveryCode);
            Render(w, "enrolled");
        }
        finally { w.Close(); }
    }
}
