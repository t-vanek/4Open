using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace FourOpen.Admin.Desktop;

// Keep the button's text, automation name, key handling and command independent of the icon.
public sealed class IconLabelExtension(string resourceKey) : MarkupExtension
{
    internal static Viewbox Glyph(string key, IResourceHost? owner = null)
    {
        var path = new ShapePath
        {
            StrokeThickness = 1.7,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round
        };
        // A popup can have a separate resource scope. Resolve its geometry at the opener.
        if (owner?.FindResource(key) is Geometry geometry)
            path.Data = geometry;
        else
            path[!ShapePath.DataProperty] = new DynamicResourceExtension(key);
        path.Bind(ShapePath.StrokeProperty, path.GetObservable(TextBlock.ForegroundProperty));
        return new Viewbox
        {
            Child = new Canvas { Width = 24, Height = 24, Children = { path } },
            Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
    }

    private Viewbox LabelGlyph()
    {
        var icon = Glyph(resourceKey);
        icon.Margin = new Thickness(0, 0, 6, 0);
        return icon;
    }

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new FuncDataTemplate<string>((text, _) => new DockPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                LabelGlyph(),
                new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }
            }
        });
}
