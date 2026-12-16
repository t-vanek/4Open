using Avalonia;
using Avalonia.Styling;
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
        ConfigureLayout();
        var secrets = new[]
        {
            AttachReveal("PasswordBox", "Reveal"), AttachReveal("RecoveryPassword", "ShowRecoveryPassword"),
            AttachReveal("NewPassword", "ShowNewPassword"), AttachReveal("ConfirmPassword", "ShowConfirmation")
        };
        TextBox AttachReveal(string field, string button)
        {
            var password = this.FindControl<TextBox>(field)!;
            var reveal = this.FindControl<Button>(button)!;
            reveal.PropertyChanged += (_, e) =>
            {
                if (e.Property == Button.IsPressedProperty)
                    password.RevealPassword = reveal.IsPressed && IsActive && !model.SigningIn;
            };
            reveal.PointerExited += (_, _) => password.RevealPassword = false;
            return password;
        }
        void HidePasswords()
        {
            foreach (var secret in secrets) secret.RevealPassword = false;
        }
        this.FindControl<Button>("ThemeSwitch")!.Click += (_, _) =>
            RequestedThemeVariant = ActualThemeVariant == ThemeVariant.Dark ? ThemeVariant.Light : ThemeVariant.Dark;
        var caps = this.FindControl<TextBlock>("CapsWarning")!;

        AttachMotion();
        var step = this.FindControl<Grid>("Step")!;
        void FocusField()
        {
            if (!IsVisible || model.Busy) return;
            string target = !model.Verified ? model.MultipleEnvironments ? "EnvironmentPicker" : "Verify"
                : model.Recovering ? model.Completed ? "ContinueRecovery" : model.NeedsName ? "RecoveryName" : model.NeedsCode ? "RecoveryCode" : "NewPassword"
                : model.ChoosingNode || model.HasInstances && model.NodeName == null && !model.MfaStep ? "NodePicker" : model.WaitingForMfa ? "OtpBox"
                : string.IsNullOrWhiteSpace(model.OperatorName) ? "Operator" : "PasswordBox";
            this.FindControl<Avalonia.Controls.Control>(target)!.Focus();
        }

        void RefreshCaps()
        {
            if (OperatingSystem.IsWindows()) caps.IsVisible = (GetKeyState(0x14) & 1) != 0;
        }

        Activated += (_, _) => RefreshCaps();
        Deactivated += (_, _) => HidePasswords();
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && model.Recovering && !model.SigningIn)
            {
                model.RecoveryCommand.Execute("Back");
                e.Handled = true;
            }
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
            if (e.PropertyName is nameof(model.Recovering) or nameof(model.MfaStep) or nameof(model.RecoveryTitle))
                Fade(step, 180);
            if (e.PropertyName == nameof(model.Message)) Fade(this.FindControl<TextBlock>("LoginError")!, 200);
            if (e.PropertyName is nameof(model.SigningIn) or nameof(model.ChoosingNode) or nameof(model.WaitingForMfa) or nameof(model.Verified) or nameof(model.Recovering) or nameof(model.RecoveryTitle))
            {
                HidePasswords();
                Dispatcher.UIThread.Post(FocusField, DispatcherPriority.Loaded);
            }
        };
        Opened += async (_, _) =>
        {
            Fade(this.FindControl<Grid>("Panel")!, 250);
            await model.StartAsync();
            FocusField();
            while (IsVisible)
            {
                await Task.Delay(TimeSpan.FromSeconds(15));
                if (IsVisible) await model.CheckAvailabilityAsync();
            }
        };
        Closed += (_, _) => model.Close();
    }
    private void ConfigureLayout()
    {
        var panel = this.FindControl<Grid>("Panel")!;
        var pane = this.FindControl<Grid>("Pane")!;
        var logo = this.FindControl<Viewbox>("Branding")!;
        var status = this.FindControl<StackPanel>("Status")!;
        var landscape = this.FindControl<Grid>("Landscape")!;
        var shade = this.FindControl<Border>("Shade")!;
        var gradient = shade.Background;
        SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Width < 740 || e.NewSize.Height < 586;
            if (Classes.Contains("compact") == compact) return;
            Classes.Set("compact", compact);
            panel.ColumnDefinitions = new(compact ? "*,0" : "42*,58*");
            panel.RowDefinitions = new(compact ? "80,*" : "*,0");
            Grid.SetColumn(pane, compact ? 0 : 1);
            Grid.SetRow(pane, compact ? 1 : 0);
            logo.Width = compact ? 136 : 236;
            logo.Margin = compact ? new Thickness(28, 0, 0, 0) : new Thickness(0, 25, 0, 0);
            logo.VerticalAlignment = compact ? Avalonia.Layout.VerticalAlignment.Center : Avalonia.Layout.VerticalAlignment.Top;
            logo.HorizontalAlignment = compact ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Center;
            status.HorizontalAlignment = compact ? Avalonia.Layout.HorizontalAlignment.Right : Avalonia.Layout.HorizontalAlignment.Center;
            status.VerticalAlignment = compact ? Avalonia.Layout.VerticalAlignment.Center : Avalonia.Layout.VerticalAlignment.Bottom;
            status.Margin = compact ? new Thickness(0, 0, 28, 0) : new Thickness(0, 0, 0, 40);
            landscape.RowDefinitions = new(compact ? "0,*,0" : "15*,74*,11*");
            var castle = (Avalonia.Media.ImageBrush)this.FindControl<Border>("Castle")!.Background!;
            castle.SourceRect = RelativeRect.Parse(compact ? "0%,9%,45.4%,19.8%" : "27.3%,0%,17.35%,49.5%");
            shade.Background = compact ? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#B008172C")) : gradient;
            this.FindControl<Grid>("Ornament")!.IsVisible = !compact;
        };
    }
}
