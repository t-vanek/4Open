using Avalonia;
using Avalonia.Controls;
using System.Runtime.InteropServices;

namespace FourOpen.Admin.Desktop;

public sealed partial class LoginWindow
{
    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfo(uint action, uint param, out int result, uint flags);
    internal static bool Motion => OperatingSystem.IsWindows() &&
        SystemParametersInfo(0x1042, 0, out var enabled, 0) && enabled != 0 &&
        Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;

    private readonly Dictionary<Avalonia.Controls.Control, int> _animations = [];
    private async void Fade(Avalonia.Controls.Control target, int milliseconds, double start = 0.3)
    {
        if (!Motion) return;
        var id = _animations[target] = _animations.GetValueOrDefault(target) + 1;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (IsVisible && clock.ElapsedMilliseconds < milliseconds)
        {
            target.Opacity = start + (1 - start) * Math.Min(1, clock.Elapsed.TotalMilliseconds / milliseconds);
            await Task.Delay(16);
            if (_animations[target] != id) return;
        }
        target.Opacity = 1;
    }

    private void AttachMotion()
    {
        var button = this.FindControl<Button>("SubmitLogin")!;
        button.PointerEntered += (_, _) => Fade(button, 150, 0.8);
        button.PropertyChanged += (_, e) =>
        {
            if (e.Property == Button.IsPressedProperty && Motion)
                button.RenderTransform = button.IsPressed ? new Avalonia.Media.ScaleTransform(0.98, 0.98) : null;
        };
        foreach (var name in new[] { "Operator", "PasswordBox" })
        {
            var field = this.FindControl<TextBox>(name)!;
            field.GotFocus += (_, _) => Fade(field, 150, 0.8);
        }
    }
}
