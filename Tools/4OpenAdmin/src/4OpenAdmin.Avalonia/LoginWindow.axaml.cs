using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using System.Runtime.InteropServices;

namespace FourOpen.Admin.Desktop;

public sealed partial class LoginWindow : Window
{
    [DllImport("user32.dll")]
    private static extern short GetKeyState(int key);

    public LoginWindow() : this(new LoginViewModel()) { }

    internal LoginWindow(LoginViewModel model)
    {
        AvaloniaXamlLoader.Load(this);
        DataContext = model;
        var password = this.FindControl<TextBox>("PasswordBox")!;
        var reveal = this.FindControl<Button>("Reveal")!;
        var caps = this.FindControl<TextBlock>("CapsWarning")!;

        void FocusField()
        {
            if (!IsVisible || model.Busy) return;
            string target = !model.Verified ? model.MultipleEnvironments ? "EnvironmentPicker" : "Verify"
                : model.WaitingForMfa ? "OtpBox"
                : string.IsNullOrWhiteSpace(model.OperatorName) ? "Operator" : "PasswordBox";
            this.FindControl<Avalonia.Controls.Control>(target)!.Focus();
        }

        void RefreshCaps()
        {
            if (OperatingSystem.IsWindows()) caps.IsVisible = (GetKeyState(0x14) & 1) != 0;
        }

        Activated += (_, _) => RefreshCaps();
        Deactivated += (_, _) => password.RevealPassword = false;
        reveal.PropertyChanged += (_, e) =>
        {
            if (e.Property == Button.IsPressedProperty)
                password.RevealPassword = reveal.IsPressed && IsActive && !model.SigningIn;
        };
        reveal.PointerExited += (_, _) => password.RevealPassword = false;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && model.SigningIn)
            {
                model.CancelLoginCommand.Execute(null);
                e.Handled = true;
            }
            if (OperatingSystem.IsWindows()) RefreshCaps();
            else if (e.KeySymbol is { Length: 1 } symbol && char.IsAsciiLetter(symbol[0]))
                caps.IsVisible = char.IsUpper(symbol[0]) != e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        }, RoutingStrategies.Tunnel);
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(model.SigningIn) or nameof(model.WaitingForMfa) or nameof(model.Verified))
            {
                password.RevealPassword = false;
                Dispatcher.UIThread.Post(FocusField, DispatcherPriority.Loaded);
            }
        };
        Opened += async (_, _) =>
        {
            await model.StartAsync();
            FocusField();
        };
        Closed += (_, _) => model.Close();
    }
}
