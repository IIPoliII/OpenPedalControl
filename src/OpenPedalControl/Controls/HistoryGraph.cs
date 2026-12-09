using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace OpenPedalControl.Controls;

/// <summary>
/// Readings over time: per 100 ms bucket the lowest and highest value, as a share (1 = 100 %). NaN marks a bucket
/// without data. The newest bucket is the last one.
/// </summary>
public sealed class HistoryTrace
{
    public HistoryTrace(IReadOnlyList<float> low, IReadOnlyList<float> high, int count)
    {
        Low = low;
        High = high;
        Count = count;
    }

    public IReadOnlyList<float> Low { get; }
    public IReadOnlyList<float> High { get; }
    public int Count { get; }
}

/// <summary>
/// Plots a <see cref="HistoryTrace"/> as a band (lowest to highest value of each pixel column), with optional shaded
/// zones at the bottom and top, and on the right how long the value stayed at each level.
/// </summary>
public sealed class HistoryGraph : FrameworkElement
{
    private const double LeftMargin = 40, BottomMargin = 18, TopMargin = 8, RightMargin = 8;
    private const double DistributionWidth = 54, DistributionGap = 10;
    private const double LevelBin = 0.02;

    private static readonly Typeface LabelTypeface = new Typeface("Segoe UI");
    private static readonly Brush LabelBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x66, 0x70, 0x85)));
    private static readonly Brush PlotBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xF7, 0xF8, 0xFA)));
    private static readonly Brush ZoneBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x1C, 0x1B, 0x22, 0x30)));
    private static readonly Brush ZoneLabelBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x47, 0x51, 0x63)));
    private static readonly Brush DefaultStroke = Frozen(new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)));
    private static readonly Pen GridPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0xE3, 0xE6, 0xEB)), 1));
    private static readonly Pen ZoneEdgePen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0xA0, 0x1B, 0x22, 0x30)), 1) { DashStyle = DashStyles.Dash });

    public static readonly DependencyProperty TraceProperty = Register<HistoryTrace?>(nameof(Trace), null);
    public static readonly DependencyProperty MinutesProperty = Register(nameof(Minutes), 15);
    public static readonly DependencyProperty MinimumProperty = Register(nameof(Minimum), 0.0);
    public static readonly DependencyProperty MaximumProperty = Register(nameof(Maximum), 1.0);
    public static readonly DependencyProperty LowZoneProperty = Register(nameof(LowZone), double.NaN);
    public static readonly DependencyProperty HighZoneProperty = Register(nameof(HighZone), double.NaN);
    public static readonly DependencyProperty LowZoneLabelProperty = Register(nameof(LowZoneLabel), "");
    public static readonly DependencyProperty HighZoneLabelProperty = Register(nameof(HighZoneLabel), "");
    public static readonly DependencyProperty StrokeProperty = Register(nameof(Stroke), DefaultStroke);
    public static readonly DependencyProperty EmptyTextProperty = Register(nameof(EmptyText), "Nothing recorded yet");

    public HistoryTrace? Trace { get => (HistoryTrace?)GetValue(TraceProperty); set => SetValue(TraceProperty, value); }

    /// <summary>Time span of the trace, for the time labels.</summary>
    public int Minutes { get => (int)GetValue(MinutesProperty); set => SetValue(MinutesProperty, value); }

    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }

    /// <summary>Shaded from the bottom up to this value (NaN: none).</summary>
    public double LowZone { get => (double)GetValue(LowZoneProperty); set => SetValue(LowZoneProperty, value); }

    /// <summary>Shaded from this value up to the top (NaN: none).</summary>
    public double HighZone { get => (double)GetValue(HighZoneProperty); set => SetValue(HighZoneProperty, value); }

    public string LowZoneLabel { get => (string)GetValue(LowZoneLabelProperty); set => SetValue(LowZoneLabelProperty, value); }
    public string HighZoneLabel { get => (string)GetValue(HighZoneLabelProperty); set => SetValue(HighZoneLabelProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public string EmptyText { get => (string)GetValue(EmptyTextProperty); set => SetValue(EmptyTextProperty, value); }

    private static DependencyProperty Register<T>(string name, T defaultValue) =>
        DependencyProperty.Register(name, typeof(T), typeof(HistoryGraph),
            new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsRender));

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double right = ActualWidth - RightMargin - DistributionWidth - DistributionGap;
        var plot = new Rect(LeftMargin, TopMargin, Math.Max(0, right - LeftMargin), Math.Max(0, ActualHeight - TopMargin - BottomMargin));
        if (plot.Width < 40 || plot.Height < 30) return;
        var levels = new Rect(plot.Right + DistributionGap, plot.Top, DistributionWidth, plot.Height);

        double min = Minimum, max = Maximum > Minimum ? Maximum : Minimum + 1;
        double Y(Rect area, double value) => area.Bottom - area.Height * (Clamp(value, min, max) - min) / (max - min);
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        Brush stroke = Stroke ?? DefaultStroke;

        dc.DrawRectangle(PlotBrush, null, plot);
        dc.DrawRectangle(PlotBrush, null, levels);
        DrawGrid(dc, plot, levels, min, max, Y, pixelsPerDip);
        DrawZones(dc, plot, levels, Y, pixelsPerDip);

        HistoryTrace? trace = Trace;
        if (trace == null || trace.Count == 0 || !DrawBand(dc, plot, trace, stroke, Y))
        {
            FormattedText empty = Text(EmptyText, 12, LabelBrush, pixelsPerDip);
            dc.DrawText(empty, new Point(plot.Left + (plot.Width - empty.Width) / 2, plot.Top + (plot.Height - empty.Height) / 2));
            return;
        }
        DrawLevels(dc, levels, trace, stroke, min, max, Y);
    }

    private void DrawGrid(DrawingContext dc, Rect plot, Rect levels, double min, double max, Func<Rect, double, double> y, double pixelsPerDip)
    {
        double step = max - min > 1.5 ? 0.5 : 0.25;
        for (double value = Math.Ceiling(min / step - 1e-9) * step; value <= max + 1e-9; value += step)
        {
            double line = Snap(y(plot, value));
            dc.DrawLine(GridPen, new Point(plot.Left, line), new Point(plot.Right, line));
            dc.DrawLine(GridPen, new Point(levels.Left, line), new Point(levels.Right, line));
            FormattedText label = Text(Math.Round(value * 100).ToString(CultureInfo.InvariantCulture) + " %", 10, LabelBrush, pixelsPerDip);
            dc.DrawText(label, new Point(plot.Left - label.Width - 5, line - label.Height / 2));
        }

        int minutes = Math.Max(1, Minutes);
        int every = minutes <= 5 ? 1 : minutes <= 30 ? 5 : 10;
        for (int ago = 0; ago <= minutes; ago += every)
        {
            double x = plot.Right - plot.Width * ago / minutes;
            if (ago > 0 && ago < minutes) dc.DrawLine(GridPen, new Point(Snap(x), plot.Top), new Point(Snap(x), plot.Bottom));
            FormattedText label = Text(ago == 0 ? "now" : "−" + ago + " min", 10, LabelBrush, pixelsPerDip);
            double left = ago == 0 ? x - label.Width : ago == minutes ? x : x - label.Width / 2;
            dc.DrawText(label, new Point(left, plot.Bottom + 3));
        }
        FormattedText time = Text("time", 10, LabelBrush, pixelsPerDip);
        dc.DrawText(time, new Point(levels.Left + (levels.Width - time.Width) / 2, levels.Bottom + 3));
    }

    private void DrawZones(DrawingContext dc, Rect plot, Rect levels, Func<Rect, double, double> y, double pixelsPerDip)
    {
        double low = LowZone, high = HighZone;
        if (!double.IsNaN(low) && low > Minimum)
        {
            double edge = y(plot, low);
            dc.DrawRectangle(ZoneBrush, null, new Rect(plot.Left, edge, plot.Width + DistributionGap + levels.Width, plot.Bottom - edge));
            DrawEdge(dc, plot, levels, edge);
            FormattedText label = Text(LowZoneLabel, 11, ZoneLabelBrush, pixelsPerDip);
            dc.DrawText(label, new Point(plot.Left + 6, Math.Max(plot.Top, edge - label.Height - 1)));
        }
        if (!double.IsNaN(high) && high < Maximum)
        {
            double edge = y(plot, high);
            dc.DrawRectangle(ZoneBrush, null, new Rect(plot.Left, plot.Top, plot.Width + DistributionGap + levels.Width, edge - plot.Top));
            DrawEdge(dc, plot, levels, edge);
            FormattedText label = Text(HighZoneLabel, 11, ZoneLabelBrush, pixelsPerDip);
            dc.DrawText(label, new Point(plot.Left + 6, Math.Min(plot.Bottom - label.Height, edge + 1)));
        }
    }

    private static void DrawEdge(DrawingContext dc, Rect plot, Rect levels, double y)
    {
        double line = Snap(y);
        dc.DrawLine(ZoneEdgePen, new Point(plot.Left, line), new Point(levels.Right, line));
    }

    /// <summary>One column per device pixel or so: from the lowest to the highest value of its buckets.</summary>
    private static bool DrawBand(DrawingContext dc, Rect plot, HistoryTrace trace, Brush stroke, Func<Rect, double, double> y)
    {
        int columns = Math.Max(1, (int)plot.Width);
        double perColumn = trace.Count / (double)columns;
        var geometry = new StreamGeometry();
        bool any = false;
        using (StreamGeometryContext context = geometry.Open())
        {
            var top = new List<Point>(columns);
            var bottom = new List<Point>(columns);
            for (int column = 0; column <= columns; column++)
            {
                bool has = false;
                double lo = 0, hi = 0;
                if (column < columns)
                {
                    int from = (int)(column * perColumn), to = Math.Max(from + 1, (int)((column + 1) * perColumn));
                    for (int i = from; i < to && i < trace.Count; i++)
                    {
                        float l = trace.Low[i], h = trace.High[i];
                        if (float.IsNaN(l) || float.IsNaN(h)) continue;
                        if (!has || l < lo) lo = l;
                        if (!has || h > hi) hi = h;
                        has = true;
                    }
                }
                if (has)
                {
                    double x = plot.Left + plot.Width * (column + 0.5) / columns;
                    double yHigh = y(plot, hi), yLow = y(plot, lo);
                    if (yLow - yHigh < 1.5)
                    {
                        double middle = (yLow + yHigh) / 2;
                        yHigh = middle - 0.75;
                        yLow = middle + 0.75;
                    }
                    top.Add(new Point(x, yHigh));
                    bottom.Add(new Point(x, yLow));
                    continue;
                }
                if (top.Count == 0) continue;
                AddFigure(context, top, bottom, plot.Width / columns / 2);
                any = true;
                top.Clear();
                bottom.Clear();
            }
        }
        if (!any) return false;
        geometry.Freeze();
        dc.PushClip(new RectangleGeometry(plot));
        dc.DrawGeometry(stroke, null, geometry);
        dc.Pop();
        return true;
    }

    /// <summary>A closed band: along the highest values, then back along the lowest.</summary>
    private static void AddFigure(StreamGeometryContext context, List<Point> top, List<Point> bottom, double halfColumn)
    {
        context.BeginFigure(new Point(top[0].X - halfColumn, top[0].Y), true, true);
        foreach (Point point in top) context.LineTo(point, false, false);
        context.LineTo(new Point(top[top.Count - 1].X + halfColumn, top[top.Count - 1].Y), false, false);
        context.LineTo(new Point(bottom[bottom.Count - 1].X + halfColumn, bottom[bottom.Count - 1].Y), false, false);
        for (int i = bottom.Count - 1; i >= 0; i--) context.LineTo(bottom[i], false, false);
        context.LineTo(new Point(bottom[0].X - halfColumn, bottom[0].Y), false, false);
    }

    /// <summary>Share of the recorded time spent at each level, square-root scaled so short stays remain visible.</summary>
    private static void DrawLevels(DrawingContext dc, Rect area, HistoryTrace trace, Brush stroke, double min, double max,
        Func<Rect, double, double> y)
    {
        int bins = Math.Max(1, (int)Math.Ceiling((max - min) / LevelBin));
        var counts = new int[bins];
        int total = 0;
        for (int i = 0; i < trace.Count; i++)
        {
            float l = trace.Low[i], h = trace.High[i];
            if (float.IsNaN(l) || float.IsNaN(h)) continue;
            double level = Clamp((l + h) / 2.0, min, max);
            counts[Math.Min(bins - 1, (int)((level - min) / LevelBin))]++;
            total++;
        }
        if (total == 0) return;

        int most = 0;
        foreach (int count in counts) most = Math.Max(most, count);
        var brush = stroke.CloneCurrentValue();
        brush.Opacity = 0.75;
        brush.Freeze();
        for (int bin = 0; bin < bins; bin++)
        {
            if (counts[bin] == 0) continue;
            double width = Math.Max(1, area.Width * Math.Sqrt(counts[bin] / (double)most));
            double top = y(area, min + (bin + 1) * LevelBin), bottom = y(area, min + bin * LevelBin);
            dc.DrawRectangle(brush, null, new Rect(area.Left, top, width, Math.Max(1, bottom - top)));
        }
    }

    private static FormattedText Text(string text, double size, Brush brush, double pixelsPerDip) =>
        new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelTypeface, size, brush, pixelsPerDip);

    private static double Snap(double value) => Math.Round(value) + 0.5;
    private static double Clamp(double value, double min, double max) => value < min ? min : value > max ? max : value;
}
