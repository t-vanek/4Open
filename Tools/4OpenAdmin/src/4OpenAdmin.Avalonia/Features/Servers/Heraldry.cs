using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using static FourOpen.Admin.Desktop.RealmStyle;
namespace FourOpen.Admin.Desktop;

internal static class Heraldry
{
    internal static Control Emblem(double px)
    {
        var c = new Canvas { Width = 120, Height = 136 };
        void Shape(string d, IBrush? fill, string? stroke = null, double weight = 1)
        {
            c.Children.Add(new Avalonia.Controls.Shapes.Path { Data = StreamGeometry.Parse(d), Fill = fill, Stroke = stroke == null ? null : B(stroke), StrokeThickness = weight, StrokeJoin = PenLineJoin.Round });
        }
        var metal = Fade(true, (0, "#FFF4C2"), (.27, "#D49B48"), (.50, "#FFEDBA"), (.77, "#B77A34"), (1, "#FCE0A0"));
        Shape("M60 4 Q80 20 110 18 L107 69 Q104 105 60 131 Q16 105 13 69 L10 18 Q40 20 60 4Z", metal, "#5C3C20", 2);
        Shape("M60 11 Q78 24 104 24 L101 68 Q98 101 60 123 Q22 101 19 68 L16 24 Q42 24 60 11Z", Fade(true, (0, "#233D65"), (.6, "#153553"), (1, "#081D35")), "#674220", 2);
        Shape("M60 16 Q80 29 99 29 L96 67 Q93 97 60 116 Q27 97 24 67 L21 29 Q40 29 60 16Z", null, "#D6AD69", 1.3);
        Shape("M60 17 V115 Q28 96 24 67 L21 29 Q40 29 60 17Z", B("#208AC8FF"));
        Shape("M60 23 L68 52 89 39 76 60 97 66 76 72 87 90 68 80 60 109 52 80 33 90 44 72 23 66 44 60 31 39 52 52Z", metal, "#6F4928", 1);
        Shape("M60 31L65 56 60 66 55 56Z M27 66L49 62 60 66 49 70Z M93 66L71 70 60 66 71 62Z M60 101L55 76 60 66 65 76Z", B("#FFF3CA"));
        Shape("M60 42L77 66 60 91 43 66Z", B("#142740"), "#F8D088", 2);
        Shape("M60 48L72 66 60 84 48 66Z", B("#317FD9"));
        Shape("M60 48L60 66 48 66Z", B("#B9F6FF"));
        Shape("M60 48L72 66 60 66Z", B("#6CDBFF"));
        Shape("M60 84L60 66 72 66Z", B("#183976"));
        return new Viewbox { Child = c }.Size(px, px * 136 / 120).Center();
    }
}
