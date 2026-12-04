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

    private static readonly Typeface AxisFont = new("Microsoft YaHei UI");
    private static readonly SolidColorBrush BackgroundBrush = new(Colors.White);
    private static readonly SolidColorBrush AxisBrush = new(Color.FromRgb(99, 108, 122));
    private static readonly SolidColorBrush LineBrush = new(Color.FromRgb(49, 94, 201));
    private static readonly LinearGradientBrush AreaBrush = new(
        Color.FromArgb(30, 49, 94, 201), Color.FromArgb(0, 49, 94, 201), 90);
    private static readonly Pen LinePen = new(LineBrush, 1.6) { LineJoin = PenLineJoin.Round };
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromRgb(229, 232, 238)), 1)
    {
        DashStyle = new DashStyle([2, 4], 0)
    };

    static ThroughputChart()
    {
        BackgroundBrush.Freeze();
        AxisBrush.Freeze();
        AreaBrush.Freeze();
        LinePen.Freeze();
        GridPen.Freeze();
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        context.DrawRoundedRectangle(BackgroundBrush, null, new Rect(RenderSize), 8, 8);
        if (ActualWidth < 85 || ActualHeight < 48) return;

        var samples = Series;
        double maximum = samples is { Count: > 0 } ? Math.Ceiling(samples.Max(sample => sample.TasksPerSecond)) : 0;
        maximum = Math.Max(maximum, 1);
        var upperLabel = Label(maximum.ToString("G4", CultureInfo.CurrentCulture));
        var zeroLabel = Label("0");
        double left = 15 + upperLabel.Width;
        double right = ActualWidth - 12;
        double top = 11;
        double bottom = ActualHeight - 23;
        if (right <= left) return;

        if (samples is not { Count: > 0 })
        {
            var empty = Label("等待运行数据");
            context.DrawText(empty, new Point((left + right - empty.Width) / 2, (top + bottom - empty.Height) / 2));
            return;
        }

        foreach (double y in new[] { top, (top + bottom) / 2, bottom })
            context.DrawLine(GridPen, new Point(left, y), new Point(right, y));

        context.DrawText(upperLabel, new Point(7, top - upperLabel.Height / 2));
        context.DrawText(zeroLabel, new Point(left - zeroLabel.Width - 8, bottom - zeroLabel.Height / 2));
        double end = samples[^1].ElapsedSeconds;
        double start = Math.Max(0, end - 60);
        var endLabel = Label(FormatTime(end));
        context.DrawText(Label(FormatTime(start)), new Point(left, bottom + 4));
        context.DrawText(endLabel, new Point(right - endLabel.Width, bottom + 4));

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
        context.DrawEllipse(LineBrush, null, last, 2.5, 2.5);
    }

    private FormattedText Label(string text) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        AxisFont, 11, AxisBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private static string FormatTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes}:{time.Seconds:00}";
    }
}
