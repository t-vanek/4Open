using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Diagnostics;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    private static string Hint(Control control)
    {
        var hint = Assert.IsType<string>(ToolTip.GetTip(control));
        Assert.False(string.IsNullOrWhiteSpace(hint), control.Name);
        return hint;
    }

    private static ShapePath VisibleGlyph(Control control)
    {
        var glyph = Assert.Single(control.GetVisualDescendants().OfType<ShapePath>());
        Assert.NotNull(glyph.Data);
        Assert.True(glyph.Data.Bounds.Width > 0 && glyph.Data.Bounds.Height > 0);
        Assert.True(glyph.IsEffectivelyVisible && glyph.Bounds.Width > 0);
        Assert.True(Assert.IsAssignableFrom<ISolidColorBrush>(glyph.Stroke).Color.A > 0);
        return glyph;
    }

    private static void CheckIconLabel(Button button)
    {
        Hint(button);
        var glyph = VisibleGlyph(button);
        var label = Assert.Single(button.GetVisualDescendants().OfType<TextBlock>());
        Assert.Equal(button.Content, label.Text);
        Assert.DoesNotContain(label.TextLayout.TextLines, line => line.HasCollapsed);
        Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(label.Foreground).Color,
                     Assert.IsAssignableFrom<ISolidColorBrush>(glyph.Stroke).Color);
    }

    private static MenuItem[] RenderMenu(MenuFlyout menu, string name)
    {
        Assert.True(menu.IsOpen);
        var host = Assert.IsAssignableFrom<Control>(Assert.IsAssignableFrom<IPopupHostProvider>(menu).PopupHost);
        Dispatcher.UIThread.RunJobs();
        host.UpdateLayout();
        var top = TopLevel.GetTopLevel(host)!;
        using var popup = top.CaptureRenderedFrame();
        Assert.NotNull(popup);
        if (Environment.GetEnvironmentVariable("ADMIN_TEST_FRAMES") is { } dir)
            popup.Save(Path.Combine(dir, name + ".png"));
        var items = host.GetVisualDescendants().OfType<MenuItem>().ToArray();
        Assert.NotEmpty(items);
        Assert.Equal(menu.Items.OfType<MenuItem>(), items);
        foreach (var item in items)
        {
            Hint(item);
            if (!item.IsChecked) VisibleGlyph(Assert.IsType<Viewbox>(item.Icon));
        }
        return items;
    }

    [AvaloniaFact]
    public async Task ToolsResolveIconsAndHintsInsideThePopup()
    {
        var vm = new Workspace();
        await vm.Attach(new FakeSession());
        var window = new ModuleTestWindow(vm) { Width = 860, Height = 650 };
        window.Show();
        try
        {
            ClickDomain(window, "modules");
            var tools = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.Name == "modules");
            Hint(tools);
            var menu = Assert.IsType<MenuFlyout>(tools.Flyout);
            var items = RenderMenu(menu, "tools-open");
            Assert.Contains(items, item => item.Name == "goto_logout");
            var auto = Assert.Single(items, item => item.Name == "goto_auto");
            Assert.False(auto.IsEnabled);
            Assert.True(ToolTip.GetShowOnDisabled(auto));
            Assert.Equal(vm.AutoHint, Hint(auto));
            menu.Hide();
            ClickDomain(window, "modules");
            Assert.Equal(items.Select(i => i.Name), RenderMenu(menu, "tools-reopened").Select(i => i.Name));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ServiceAndNotificationTabsKeepTheirLabelsAndIconsAtCompactWidths()
    {
        var vm = new Workspace();
        await vm.Attach(new FakeSession { Frame = OrderedExample() });
        var window = new ModuleTestWindow(vm) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            vm.Services.Selected = vm.Services.Rows.First();
            foreach (var width in new[] { 1200, 860 })
            {
                window.Width = width;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var tabs = window.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("tab") && b.Command == vm.Services.TabCommand).ToArray();
                Assert.Equal(4, tabs.Length);
                Assert.All(tabs, CheckIconLabel);
                var policy = tabs.Single(b => Equals(b.CommandParameter, "policy"));
                Assert.Contains("závislosti", Hint(policy));
                var point = policy.TranslatePoint(new Point(policy.Bounds.Width / 2, policy.Bounds.Height / 2), window);
                Assert.NotNull(point);
                window.MouseMove(point.Value);
                ToolTip.SetIsOpen(policy, true);
                Assert.True(ToolTip.GetIsOpen(policy));
                var tip = Assert.IsType<ToolTip>(policy.GetValue(ToolTipDiagnostics.ToolTipProperty));
                Assert.Equal(Hint(policy), tip.Content);
                if (Environment.GetEnvironmentVariable("ADMIN_TEST_FRAMES") != null)
                {
                    // Capture the settled Fluent fade-in only when exporting screenshots.
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
                    await Task.Delay(300);
                    Render(window, $"service-hint-{width}");
                }
                ToolTip.SetIsOpen(policy, false);
                window.MouseMove(new Point(2, 2));
            }
            ClickDomain(window, "Bell");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var filters = window.FindControl<NotificationFlyout>("Alerts")!.GetVisualDescendants()
                .OfType<Button>().Where(b => b.Classes.Contains("tab") && b.IsEffectivelyVisible).ToArray();
            Assert.Equal(3, filters.Length);
            Assert.All(filters, CheckIconLabel);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void LoginHintsStayIndependentOfCredentialsInBothThemes()
    {
        var vm = new LoginViewModel(() => new FakeResolver(), (_, _, _, _, _) => throw new InvalidOperationException());
        var window = new LoginWindow(vm) { Width = 460, Height = 540 };
        window.Show();
        try
        {
            var password = window.FindControl<TextBox>("PasswordBox")!;
            var hint = Hint(password);
            vm.Password = "test-only-password";
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                window.RequestedThemeVariant = theme;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.Equal(hint, Hint(password));
                Assert.DoesNotContain(vm.Password, Hint(window.FindControl<Button>("Reveal")!));
                var forgot = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                    b => b.IsEffectivelyVisible && Equals(b.CommandParameter, "Send"));
                CheckIconLabel(forgot);
            }
        }
        finally { window.Close(); }
    }
}
