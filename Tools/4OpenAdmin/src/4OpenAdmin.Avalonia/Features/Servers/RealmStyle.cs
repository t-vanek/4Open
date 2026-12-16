using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Controls.Presenters;
using Avalonia.Automation;
using Avalonia.Controls.Primitives;
namespace FourOpen.Admin.Desktop;

internal static class RealmStyle
{
    public const string Night = "#0B1422", Surface = "#131F31", BorderColor = "#2A394E", Muted = "#A0B2C9", Light = "#F2F5FB", Gold = "#F7CF89", GoldInk = "#261C12", Mint = "#79DEBD", Red = "#FFA291", Blue = "#97C8FA";
    public static readonly FontFamily Serif = new("Georgia, Noto Serif, DejaVu Serif");
    static readonly Bitmap Modules = new(AssetLoader.Open(new Uri("avares://4OpenAdmin.Avalonia/Assets/Modules.png")));
    static readonly Bitmap Logo = new(AssetLoader.Open(new Uri("avares://4OpenAdmin.Avalonia/Assets/4Open.png")));
    public static IBrush B(string s) => Brush.Parse(s);
    public static LinearGradientBrush Fade(bool vertical, params (double pos, string color)[] steps)
    {
        var b = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(vertical ? 0 : 1, vertical ? 1 : 0, RelativeUnit.Relative) };
        foreach (var (pos, c) in steps) b.GradientStops.Add(new GradientStop(Color.Parse(c), pos)); return b;
    }
    public static Control Wordmark()
    {
        var image = new Image
        {
            Width = 1920,
            Height = 680,
            Source = Logo,
            Stretch = Stretch.Fill,
            Clip = StreamGeometry.Parse("F0 M66 405 Q92 401 130 359 L230 235 244 206 249 205 Q253 253 277 279 L278 285 262 285 262 375 Q276 374 277 348 L281 347 303 407 302 412 262 412 262 433 289 457 288 462 196 462 196 456 Q226 446 226 433 L226 412 66 412Z M154 375H225V298L221 302V298Z M298 382 C298 335 324 302 367 302 C408 302 436 335 436 381 C436 428 407 462 367 462 C327 462 298 430 298 382Z M334 382 C334 355 351 343 367 343 C387 343 401 361 401 383 C401 407 386 422 367 422 C345 422 334 406 334 382Z M431 338 Q477 344 531 326 L531 344 Q548 353 549 374 C550 404 520 419 481 415 L481 433 505 453 504 458 432 458 432 452 Q451 445 451 434 L451 358Z M482 368 V386 Q510 387 516 376 Q510 362 482 368Z M536 338 H589 Q607 338 628 330 L631 376 628 380 617 371 V415 L605 407 H584 V429 H608 Q624 429 643 408 L629 463 611 458 H536 V452 Q555 447 555 434 V358Z M583 366 V383 H604 L618 371 606 366Z M634 338 L699 338 Q725 331 733 301 L736 302 Q740 321 757 344 L742 359 742 429 Q743 443 759 452 L759 458 H699 L698 453 711 442 673 390 673 433 692 452 692 458 H631 L631 452 Q645 448 646 432 V359Z M691 351 L714 395 V352 Q710 346 700 346Z")
        };
        Canvas.SetLeft(image, -54); Canvas.SetTop(image, -195);
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
        return new Viewbox { Child = new Canvas { Width = 716, Height = 279, ClipToBounds = true, Children = { image } } }.Size(108, 43).Center();
    }
    public static readonly FontFamily Sans = new("avares://Avalonia.Fonts.Inter/Assets#Inter");
    public static ImageBrush Art(double x = 4, double y = 2, double w = 981, double h = 390, bool logo = false) => new(logo ? Logo : Modules)
    {
        SourceRect = new RelativeRect(x, y, w, h, RelativeUnit.Absolute),
        Stretch = logo ? Stretch.Fill : Stretch.UniformToFill
    };
    public static T Space<T>(this T c, double l, double t = 0, double r = 0, double b = 0) where T : Control { c.Margin = new Thickness(l, t, r, b); return c; }
    public static T Size<T>(this T c, double w = double.NaN, double h = double.NaN) where T : Control { c.Width = w; c.Height = h; return c; }
    public static T Pos<T>(this T c, HorizontalAlignment x = HorizontalAlignment.Stretch, VerticalAlignment y = VerticalAlignment.Center) where T : Control { c.HorizontalAlignment = x; c.VerticalAlignment = y; return c; }
    public static T Left<T>(this T c) where T : Control => c.Pos(HorizontalAlignment.Left);
    public static T Right<T>(this T c) where T : Control => c.Pos(HorizontalAlignment.Right);
    public static T Center<T>(this T c) where T : Control => c.Pos(HorizontalAlignment.Center);
    public static TextBlock Txt(string s, double px = 14, string c = Light, int weight = 400, bool wrap = false, bool serif = false, double track = 0) => new()
    {
        Text = s,
        FontSize = px,
        Foreground = B(c),
        FontWeight = (FontWeight)weight,
        FontFamily = serif ? Serif : Sans,
        LetterSpacing = track,
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
        LineHeight = wrap ? px * 1.52 : double.NaN
    };
    public static TextBlock Heading(string s, double px = 24) => Txt(s, px, "#FFF2D9", 600, false, true);
    public static TextBlock Cap(string s, string color = Muted) => Txt(s.ToUpperInvariant(), 11.3, color, 600, track: 1.55);
    public static Border Box(Control? child = null, string color = "Transparent", double rad = 0, string? edge = null, double pad = 0) => new()
    {
        Child = child,
        Background = B(color),
        CornerRadius = new CornerRadius(rad),
        BorderBrush = edge == null ? null : B(edge),
        BorderThickness = new Thickness(edge == null ? 0 : 1),
        Padding = new Thickness(pad),
        ClipToBounds = true
    };
    public static Border Paint(IBrush brush, Control? c = null, double r = 0) => new() { Background = brush, Child = c, CornerRadius = new(r), ClipToBounds = true };
    public static StackPanel H(double gap, params Control[] c)
    {
        var panel = new StackPanel { Spacing = gap, Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.AddRange(c); return panel;
    }
    public static StackPanel V(double gap, params Control[] c)
    {
        var panel = new StackPanel { Spacing = gap, Orientation = Orientation.Vertical };
        panel.Children.AddRange(c); return panel;
    }
    public static Grid Col(string def, params Control[] items)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions(def) };
        for (int i = 0; i < items.Length; i++) { Grid.SetColumn(items[i], i); g.Children.Add(items[i]); }
        return g;
    }
    public static Grid Row(string def, params Control[] items)
    {
        var g = new Grid { RowDefinitions = new RowDefinitions(def) };
        for (int i = 0; i < items.Length; i++) { Grid.SetRow(items[i], i); g.Children.Add(items[i]); }
        return g;
    }
    public static Grid Layers(params Control[] items) { var g = new Grid(); g.Children.AddRange(items); return g; }
    public static Border Rule(string color = BorderColor) => Box(null, color).Size(h: 1);
    public static Border Dot(string color, int size = 7) => Box(null, color, 12).Size(size, size).Center();
    public static ScrollViewer Scroll(Control content) => new() { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    public static Button Act(Control content, Action? click, string label, string? id = null, string? hover = "#142F5171", string? tip = null)
    {
        var b = new Button
        {
            Name = id,
            Background = B("Transparent"),
            BorderThickness = new(0),
            Padding = new(0),
            MinWidth = 0,
            MinHeight = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Cursor = new Cursor(StandardCursorType.Hand),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        var surround = Box(content, "Transparent", 8);
        b.Template = new FuncControlTemplate<Button>((_, _) => surround);
        if (click != null) b.Click += (_, _) => click();
        AutomationProperties.SetName(b, label);
        ToolTip.SetTip(b, tip ?? label);
        ToolTip.SetShowOnDisabled(b, true);
        b.PointerEntered += (_, _) => { if (hover != null) surround.Background = B(hover); content.Opacity = .82; };
        b.PointerExited += (_, _) => { surround.Background = B("Transparent"); content.Opacity = 1; };
        b.GotFocus += (_, _) => surround.Background = B("#315479");
        b.LostFocus += (_, _) => surround.Background = B("Transparent");
        return b;
    }
    public static Control Link(string text, Action click, string? id = null, string ico = "forward", string? tip = null) =>
        Act(H(8, Txt(text, 14, Gold, 600), Icon(ico, 16, Gold)).Space(4, 6, 4, 6), click, text, id, tip: tip).Right();
    public static Control Glyph(string name, string fg, string bg, int size = 38) => Box(Icon(name, size * .53, fg), bg, 10).Size(size, size).Center();
    public static Control Icon(string name, double px = 20, string c = Muted)
    {
        var shape = name switch
        {
            "chip" => "M5 5H19V19H5Z M9 9H15V15H9Z M9 2V5 M15 2V5 M9 19V22 M15 19V22 M2 9H5 M2 15H5 M19 9H22 M19 15H22",
            "drive" => "M2 14L6 4H18L22 14V20H2Z M2 14H22 M6 17H7 M11 17H12",
            "memory" => "M2 5H22V17H2Z M5 17V20 M10 17V20 M15 17V20 M20 17V20 M6 9V13 M12 9V13 M18 9V13",
            "upload" => "M12 16V2 M6 8L12 2 18 8 M3 16V21H21V16",
            "channels" => "M2 5H22 M2 12H22 M2 19H22 M6 2V8 M17 9V15 M9 16V22",
            "overview" => "M3 3H10V10H3Z M14 3H21V10H14Z M3 14H10V21H3Z M14 14H21V21H14Z",
            "mountain" => "M1 20L10 4 19 20Z M13 10L16 6 23 20H19 M6 11L9 13 11 10 14 12",
            "network" => "M9 2H15V8H9Z M3 16H9V22H3Z M15 16H21V22H15Z M12 8V12 M6 16V12H18V16",
            "forward" => "M4 12H20 M13 5L20 12 13 19",
            "right" => "M9 5L16 12 9 19",
            "down" => "M5 9L12 16 19 9",
            "back" => "M15 5L8 12 15 19",
            "close" => "M5 5L19 19 M19 5L5 19",
            "diamond" => "M12 2L22 12 12 22 2 12Z M12 8L16 12 12 16 8 12Z",
            "home" => "M2 21H22 M3 21V7H6V10H9V5L12 2 15 5V10H18V7H21V21 M9 21V16Q12 12 15 16V21 M12 6V8 M6 13V15 M18 13V15",
            "check" => "M3 12L9 18 21 5",
            "ok" => "M22 12A10 10 0 1 1 2 12A10 10 0 1 1 22 12 M7 12L11 16 17 9",
            "problem" => "M12 3Q13 3 14 5L22 19Q23 21 20 21H4Q1 21 2 19L10 5Q11 3 12 3Z M12 9V14 M12 17V17.25",
            "info" => "M22 12A10 10 0 1 1 2 12A10 10 0 1 1 22 12 M12 11V17 M12 7V7.3",
            "map" => "M2 5L9 2 15 5 22 2V19L15 22 9 19 2 22Z M9 2V19 M15 5V22",
            "layers" => "M2 7L12 2 22 7 12 12Z M2 12L12 17 22 12 M2 17L12 22 22 17",
            "clock" => "M22 12A10 10 0 1 1 2 12A10 10 0 1 1 22 12 M12 6V12L16 14",
            "players" => "M15 21V19Q15 15 8.5 15Q2 15 2 19V21 M12.5 7A4 4 0 1 0 4.5 7A4 4 0 1 0 12.5 7 M16 3Q23 7 16 11 M17 15Q22 16 22 20V21",
            "key" => "M2 21V17L11 8A6 6 0 1 1 16 13L13 16H10V19H7V21Z M17 6L18 7",
            "download" => "M12 2V16 M6 10L12 16 18 10 M3 16V21H21V16",
            "book" => "M3 4Q8 2 12 6Q16 2 21 4V20Q16 18 12 22Q8 18 3 20Z M12 6V22 M6 8L9 9 M6 12L9 13 M15 9L18 8 M15 13L18 12",
            "bell" => "M3 17Q6 14 6 9Q6 3 12 3Q18 3 18 9Q18 14 21 17Z M9 20Q12 24 15 20 M12 1V3",
            "pulse" => "M1 12H6L10 3 14 21 18 12H23",
            "terminal" => "M2 4H22V20H2Z M6 9L9 12L6 15 M12 15H17",
            "copy" => "M9 8H21V22H9Z M5 16H3V2H15V4",
            "sort" => "M3 5H17 M3 11H13 M3 17H9 M18 10V21L14 17 M18 21L22 17",
            "search" => "M17 10A7 7 0 1 1 3 10A7 7 0 1 1 17 10 M15 15L22 22",
            _ => "M2 12H22"
        };
        var line = new Avalonia.Controls.Shapes.Path { Data = StreamGeometry.Parse(shape), Stroke = B(c), StrokeThickness = 1.8, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round };
        var canvas = new Canvas { Width = 24, Height = 24, Children = { line } };
        return new Viewbox { Child = canvas }.Size(px, px).Center();
    }
}
