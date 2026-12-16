using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using FourOpen.Orchestrator.Contracts.V2;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [AvaloniaTheory]
    [InlineData(960, 620)]
    [InlineData(460, 540)]
    public async Task ProfileDisplaysInstanceAboveCredentialsBeforeLogin(int width, int height)
    {
        AgentChoice[] choices = [
            new(new("lab", Guid.NewGuid(), 1281), "Praha-01"),
            new(new("lab", Guid.NewGuid(), 1282), "Brno-02")];
        int attempts = 0;
        var vm = new LoginViewModel(() => new FakeResolver(instances: choices), (_, _, _, _, _) =>
        {
            attempts++;
            throw new InvalidOperationException();
        });
        var window = new LoginWindow(vm) { Width = width, Height = height };
        window.Show();
        try
        {
            var picker = window.FindControl<ComboBox>("NodePicker")!;
            vm.OperatorName = "operator.demo";
            vm.Password = "test";
            await vm.LoginCommand.ExecuteAsync(null);
            Assert.Equal(0, attempts);
            Assert.Contains("instanci", vm.Message);
            vm.Message = "";
            picker.SelectedIndex = 1;
            Render(window, $"login-instance-{width}");
            Assert.True(picker.IsEffectivelyVisible && picker.IsEffectivelyEnabled);
            Assert.True(window.FindControl<TextBox>("Operator")!.IsEffectivelyVisible);
            Assert.True(window.FindControl<Button>("SubmitLogin")!.IsEffectivelyVisible);
            Assert.Equal(choices[1], vm.PreferredInstance);
            var scroll = window.FindControl<ScrollViewer>("FormScroll")!;
            Assert.True(scroll.Extent.Height <= scroll.Viewport.Height + 1);
            vm.EnvironmentName = null;
            Assert.Empty(vm.NodeNames);
            Assert.Null(vm.PreferredInstance);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(960, 620)]
    [InlineData(460, 540)]
    public async Task LoginSelectsOneNodeAfterCredentialsAndClearsSelection(int width, int height)
    {
        var vm = new LoginViewModel(() => new FakeResolver(), (_, _, _, _, _) => throw new InvalidOperationException());
        var window = new LoginWindow(vm) { Width = width, Height = height };
        window.Show();
        try
        {
            vm.SigningIn = true;
            vm.MfaStep = true;
            AgentChoice[] choices = [
                new(new("lab", Guid.NewGuid(), 1281), "Praha-01"),
                new(new("lab", Guid.NewGuid(), 1282), "Brno-02")];
            var pending = vm.ChooseNode(choices, default);
            Assert.False(vm.LoginDefault || vm.Busy || vm.MfaStep || vm.CredentialsVisible);
            var picker = window.FindControl<ComboBox>("NodePicker")!;
            window.UpdateLayout();
            Assert.True(picker.IsEffectivelyVisible && picker.IsEffectivelyEnabled);
            Assert.Null(picker.SelectedItem);
            vm.OpenNodeCommand.Execute(null);
            Assert.False(pending.IsCompleted);
            vm.Message = "";
            picker.SelectedIndex = 1;
            Render(window, $"select-agent-{width}");
            vm.OpenNodeCommand.Execute(null);
            Assert.Equal(choices[1], await pending.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Empty(vm.NodeNames);
            using var cancel = new CancellationTokenSource();
            var again = vm.ChooseNode(choices, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => again);
            Assert.False(vm.ChoosingNode);
            Assert.Null(vm.NodeName);
        }
        finally { window.Close(); }
    }
}
