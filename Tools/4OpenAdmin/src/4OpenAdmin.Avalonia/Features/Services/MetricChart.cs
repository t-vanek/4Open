using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace FourOpen.Admin.Desktop;

public readonly record struct ChartPoint(double Position, uint Value, bool Gap);
public sealed record ChartSeries(ChartPoint[] Points)
{
    public string Range => Points.Length == 0 ? "Bez měření" : $"0 – {Points.Max(x => x.Value)}";
    public string Latest => Points.Length == 0 ? "—" : Points[^1].Value.ToString();
}

public sealed class MetricChart : Avalonia.Controls.Control
{
    public static readonly StyledProperty<ChartSeries?> SeriesProperty =
        AvaloniaProperty.Register<MetricChart, ChartSeries?>(nameof(Series));
    public ChartSeries? Series { get => GetValue(SeriesProperty); set => SetValue(SeriesProperty, value); }
    private static readonly Pen GridLine = new(Brush.Parse("#2A4055"));
    private static readonly Pen Curve = new(Brush.Parse("#70D8BC"), 1.8);
    static MetricChart() => AffectsRender<MetricChart>(SeriesProperty);

    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width - 6, height = Bounds.Height - 6;
        if (width <= 0 || height <= 0) return;
        for (int i = 0; i <= 2; i++)
            context.DrawLine(GridLine, new(3, 3 + height * i / 2), new(3 + width, 3 + height * i / 2));
        if (Series?.Points is not { Length: > 0 } points) return;
        double max = Math.Max(1, points.Max(p => p.Value));
        Point? previous = null;
        foreach (var p in points)
        {
            var next = new Point(3 + width * Math.Clamp(p.Position, 0, 1), 3 + height * (1 - p.Value / max));
            if (previous is { } start && !p.Gap) context.DrawLine(Curve, start, next);
            else context.DrawEllipse(Curve.Brush, null, next, 2, 2);
            previous = next;
        }
        if (previous is { } end) context.DrawEllipse(Curve.Brush, null, end, 2.5, 2.5);
    }
}
