using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace AutoMan.Desktop.Views;

/// <summary>Draws measured completion rates against elapsed session time.</summary>
public sealed class ThroughputChart : FrameworkElement
{
    public static readonly DependencyProperty SeriesProperty = DependencyProperty.Register(
        nameof(Series), typeof(IReadOnlyList<ThroughputSample>), typeof(ThroughputChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<ThroughputSample>? Series
    {
        get => (IReadOnlyList<ThroughputSample>?)GetValue(SeriesProperty);
        set => SetValue(SeriesProperty, value);
    }

    private static readonly Typeface AxisFont = new("Segoe UI, Microsoft YaHei UI");
    private static readonly SolidColorBrush AxisBrush = new(Color.FromRgb(96, 117, 146));
    private static readonly SolidColorBrush GridBrush = new(Color.FromRgb(210, 226, 246));
    private static readonly SolidColorBrush LineBrush = new(Color.FromRgb(18, 100, 245));
    private static readonly SolidColorBrush HaloBrush = new(Color.FromArgb(44, 18, 100, 245));
    private static readonly LinearGradientBrush AreaBrush = new(
        Color.FromArgb(66, 18, 100, 245), Color.FromArgb(5, 18, 100, 245), 90);
    private static readonly Pen LinePen = new(LineBrush, 2.2) { LineJoin = PenLineJoin.Round };
    private static readonly Pen MarkerRing = new(Brushes.White, 1.5);

    static ThroughputChart()
    {
        AxisBrush.Freeze();
        GridBrush.Freeze();
        HaloBrush.Freeze();
        AreaBrush.Freeze();
        LinePen.Freeze();
        MarkerRing.Freeze();
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        context.DrawRectangle(Brushes.White, null, new Rect(RenderSize));
        if (ActualWidth < 85 || ActualHeight < 54) return;

        var samples = Series;
        double maximum = samples is { Count: > 0 }
            ? Math.Max(1, Math.Ceiling(samples.Max(sample => sample.TasksPerSecond))) : 1;
        double end = samples is { Count: > 0 } ? samples[^1].ElapsedSeconds : 60;
        double start = Math.Max(0, end - 60);
        var upperLabel = Label(maximum.ToString("G4", CultureInfo.CurrentCulture));
        var middleLabel = Label((maximum / 2).ToString("G4", CultureInfo.CurrentCulture));
        double left = 10 + Math.Max(upperLabel.Width, middleLabel.Width);
        double right = ActualWidth - 9;
        double top = 9;
        double bottom = ActualHeight - 24;
        if (right - left < 32) return;

        // Center each one-pixel grid line on a device pixel, even at fractional DPI scales.
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        var gridPen = new Pen(GridBrush, 1 / scale) { DashStyle = new DashStyle([3 * scale, 4 * scale], 0) };
        void DrawGridLine(double y, FormattedText label)
        {
            y = (Math.Floor(y * scale) + 0.5) / scale;
            context.DrawLine(gridPen, new Point(left, y), new Point(right, y));
            context.DrawText(label, new Point(left - label.Width - 9, y - label.Height / 2));
        }

        DrawGridLine(top, upperLabel);
        if (bottom - top >= 40) DrawGridLine((top + bottom) / 2, middleLabel);
        DrawGridLine(bottom, Label("0"));
        DrawTimeLabels(context, start, end, left, right, bottom + 6);

        if (samples is not { Count: > 0 })
        {
            var empty = Label("等待运行数据", 12);
            if (right - left >= empty.Width + 24 && bottom - top >= 32)
            {
                double x = (left + right - empty.Width) / 2;
                double y = (top + bottom - empty.Height) / 2;
                context.DrawRectangle(Brushes.White, null, new Rect(x - 10, y, empty.Width + 20, empty.Height));
                context.DrawText(empty, new Point(x, y));
            }
            return;
        }

        Point Project(ThroughputSample sample) => new(
            end > start ? left + (sample.ElapsedSeconds - start) / (end - start) * (right - left) : left,
            bottom - sample.TasksPerSecond / maximum * (bottom - top));

        var last = Project(samples[^1]);
        if (samples.Count > 1)
        {
            var graph = new StreamGeometry();
            using (var shape = graph.Open())
            {
                var first = Project(samples[0]);
                shape.BeginFigure(new Point(first.X, bottom), isFilled: true, isClosed: false);
                shape.LineTo(first, isStroked: false, isSmoothJoin: false);
                for (int i = 1; i < samples.Count; i++)
                    shape.LineTo(Project(samples[i]), isStroked: true, isSmoothJoin: false);
                shape.LineTo(new Point(last.X, bottom), isStroked: false, isSmoothJoin: false);
            }
            graph.Freeze();
            context.DrawGeometry(AreaBrush, LinePen, graph);
        }
        context.DrawEllipse(HaloBrush, null, last, 7.5, 7.5);
        context.DrawEllipse(LineBrush, MarkerRing, last, 3.8, 3.8);
    }

    private void DrawTimeLabels(DrawingContext context, double start, double end, double left, double right, double y)
    {
        var first = Label(FormatTime(start));
        var last = Label(FormatTime(end));
        if (last.Width > right - left) return;
        context.DrawText(last, new Point(right - last.Width, y));
        if (first.Text == last.Text || right - left < first.Width + last.Width + 16) return;
        context.DrawText(first, new Point(left, y));

        // Avoid repeated seconds during startup and leave room for hour-length timestamps.
        int divisions = end - start >= 4 ? 4 : 2;
        if (end - start < divisions || (right - left) / divisions < 1.5 * last.Width + 12) return;
        for (int i = 1; i < divisions; i++)
        {
            double fraction = (double)i / divisions;
            var label = Label(FormatTime(start + fraction * (end - start)));
            context.DrawText(label, new Point(left + fraction * (right - left) - label.Width / 2, y));
        }
    }

    private FormattedText Label(string text, double size = 11) => new(text, CultureInfo.CurrentUICulture,
        FlowDirection.LeftToRight, AxisFont, size, AxisBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private static string FormatTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes}:{time.Seconds:00}";
    }
}
