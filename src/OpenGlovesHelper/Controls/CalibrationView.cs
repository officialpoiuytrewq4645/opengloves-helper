using System.Globalization;
using System.Windows;
using System.Windows.Media;
using OpenGlovesHelper.Core.Model;

namespace OpenGlovesHelper.Controls;

/// <summary>
/// Five panels, one per finger: the sin/cos "circle" (raw sensor mode only) and a curl bar.
/// A good calibration shows the dots lying on the dashed circle and going around its centre.
/// </summary>
public sealed class CalibrationView : FrameworkElement
{
    public sealed class FingerState
    {
        public (double Sin, double Cos)[] Samples { get; set; } = [];
        public (double SinCenter, double SinRadius, double CosCenter, double CosRadius)? Calibration { get; set; }
        public double? Curl { get; set; } // processed 0..1
        public double? RawCurl { get; set; } // before the range is applied
        public double FullMin { get; set; } // captured full range of motion
        public double FullMax { get; set; } = 1;
        public double Open { get; set; } // where 0% and 100% are set (raw units)
        public double Closed { get; set; } = 1;
        public string RangeText { get; set; } = "";

        // tilt between the two channels (radians): dots are drawn with it removed, so a good fit is a round circle
        public double Phase { get; set; }
    }


    private static readonly Brush PanelBrush = Frozen(Color.FromRgb(0xF7, 0xF8, 0xFA));
    private static readonly Brush DotBrush = Frozen(Color.FromArgb(0x70, 0x2F, 0x6F, 0xEB));
    private static readonly Brush CurrentBrush = Frozen(Color.FromRgb(0xE8, 0x5D, 0x2A));
    private static readonly Brush TextBrush = Frozen(Color.FromRgb(0x33, 0x3A, 0x44));
    private static readonly Brush BarBrush = Frozen(Color.FromRgb(0x3D, 0xB8, 0x8C));
    private static readonly Pen GuidePen = FrozenPen(Color.FromRgb(0xAA, 0xB2, 0xBD), 1, true);
    private static readonly Pen AxisPen = FrozenPen(Color.FromRgb(0xDD, 0xE2, 0xE8), 1, false);
    private static readonly Brush ActiveBandBrush = Frozen(Color.FromArgb(0x55, 0x3D, 0xB8, 0x8C));
    private static readonly Pen TickPen = FrozenPen(Color.FromRgb(0x33, 0x3A, 0x44), 2, false);

    public FingerState[] Fingers { get; } = Enumerable.Range(0, 5).Select(_ => new FingerState()).ToArray();
    public bool ShowCircles { get; set; }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Color color, double width, bool dashed)
    {
        var pen = new Pen(new SolidColorBrush(color), width);
        if (dashed) pen.DashStyle = DashStyles.Dash;
        pen.Freeze();
        return pen;
    }

    protected override void OnRender(DrawingContext context)
    {
        double panelWidth = RenderSize.Width / 5;
        for (int finger = 0; finger < 5; finger++)
            DrawFinger(context, new Rect(finger * panelWidth + 4, 0, panelWidth - 8, RenderSize.Height), finger);
    }

    private void DrawFinger(DrawingContext context, Rect area, int finger)
    {
        var state = Fingers[finger];
        context.DrawRoundedRectangle(PanelBrush, null, area, 6, 6);
        DrawText(context, GloveFrame.FingerNames[finger], new Point(area.Left + 8, area.Top + 6), 13, true);

        double barWidth = 14, barsWidth = barWidth * 2 + 30;
        double size = Math.Min(area.Width - barsWidth - 20, area.Height - 70);
        var plot = new Rect(area.Left + 8, area.Top + 28, size, size);

        if (ShowCircles) DrawCircle(context, plot, state);
        else DrawText(context, "Sensor circles show in raw sensor mode", new Point(plot.Left, plot.Top + size / 2 - 8), 10.5, false, plot.Width);

        // full range bar (open/closed ticks inside the whole range of motion), then the output bar (0..100%)
        var fullBar = new Rect(area.Right - barWidth * 2 - 18, plot.Top, barWidth, size);
        DrawFullRangeBar(context, fullBar, state);

        var bar = new Rect(area.Right - barWidth - 8, plot.Top, barWidth, size);
        context.DrawRectangle(Brushes.White, GuidePen, bar);
        if (state.Curl is { } curl)
        {
            double fill = Math.Clamp(curl, 0, 1) * bar.Height;
            context.DrawRectangle(BarBrush, null, new Rect(bar.Left, bar.Bottom - fill, bar.Width, fill));
            DrawText(context, $"{curl * 100:F0}%", new Point(bar.Left - 4, bar.Bottom + 2), 11, false);
        }

        DrawText(context, state.RangeText, new Point(area.Left + 8, plot.Bottom + 20), 10.5, false, area.Width - 16);
    }

    // bottom = the open end, so it reads the same way as the output bar next to it
    private static void DrawFullRangeBar(DrawingContext context, Rect bar, FingerState state)
    {
        // scale covers the captured range and both set points (a set point can lie past what was captured)
        bool openIsLow = state.Open <= state.Closed;
        double low = Math.Min(Math.Min(state.FullMin, state.FullMax), Math.Min(state.Open, state.Closed));
        double high = Math.Max(Math.Max(state.FullMin, state.FullMax), Math.Max(state.Open, state.Closed));
        double bottomValue = openIsLow ? low : high, topValue = openIsLow ? high : low;
        double span = topValue - bottomValue;
        double ToY(double value) => bar.Bottom - Math.Clamp(Math.Abs(span) < 1e-6 ? 0 : (value - bottomValue) / span, -0.05, 1.05) * bar.Height;

        context.DrawRectangle(Brushes.White, GuidePen, bar);
        double openY = ToY(state.Open), closedY = ToY(state.Closed);
        double bandTop = Math.Max(bar.Top, Math.Min(openY, closedY)), bandBottom = Math.Min(bar.Bottom, Math.Max(openY, closedY));
        if (bandBottom > bandTop) context.DrawRectangle(ActiveBandBrush, null, new Rect(bar.Left, bandTop, bar.Width, bandBottom - bandTop));

        // labels: keep them apart when the ticks are close (closed is above open)
        double closedLabelY = Math.Min(closedY - 8, openY - 8 - 12);
        foreach (var (y, labelY, label) in new[] { (openY, openY - 8, "O"), (closedY, closedLabelY, "C") })
        {
            context.DrawLine(TickPen, new Point(bar.Left - 5, y), new Point(bar.Right + 2, y));
            DrawText(context, label, new Point(bar.Left - 14, labelY), 10.5, true);
        }

        if (state.RawCurl is { } current)
            context.DrawEllipse(CurrentBrush, null, new Point(bar.Left + bar.Width / 2, ToY(current)), 4, 4);
        DrawText(context, "full", new Point(bar.Left - 2, bar.Bottom + 2), 10, false);
    }

    private static void DrawCircle(DrawingContext context, Rect plot, FingerState state)
    {
        var samples = state.Samples;
        var center = new Point(plot.Left + plot.Width / 2, plot.Top + plot.Height / 2);
        double radius = plot.Width / 2 * 0.8;

        context.DrawLine(AxisPen, new Point(plot.Left, center.Y), new Point(plot.Right, center.Y));
        context.DrawLine(AxisPen, new Point(center.X, plot.Top), new Point(center.X, plot.Bottom));
        context.DrawEllipse(null, GuidePen, center, radius, radius);
        context.DrawEllipse(TextBrush, null, center, 2.5, 2.5);
        if (samples.Length == 0) return;

        // normalise with the current calibration if there is one, else just fit the samples into the box
        double sinCenter, sinRadius, cosCenter, cosRadius;
        if (state.Calibration is { } calibration && calibration.SinRadius > 1 && calibration.CosRadius > 1)
            (sinCenter, sinRadius, cosCenter, cosRadius) = calibration;
        else
        {
            double sinMin = samples.Min(sample => sample.Sin), sinMax = samples.Max(sample => sample.Sin);
            double cosMin = samples.Min(sample => sample.Cos), cosMax = samples.Max(sample => sample.Cos);
            (sinCenter, sinRadius) = ((sinMin + sinMax) / 2, Math.Max(1, (sinMax - sinMin) / 2));
            (cosCenter, cosRadius) = ((cosMin + cosMax) / 2, Math.Max(1, (cosMax - cosMin) / 2));
        }

        Point ToScreen((double Sin, double Cos) sample)
        {
            var point = Core.Processing.SensorEllipseFit.ToUnitCircle((sample.Sin - sinCenter) / sinRadius, (sample.Cos - cosCenter) / cosRadius, state.Calibration != null ? state.Phase : 0);
            double x = Math.Clamp(point.Cos, -1.2, 1.2);
            double y = Math.Clamp(point.Sin, -1.2, 1.2);
            return new Point(center.X + x * radius, center.Y - y * radius);
        }

        foreach (var sample in samples) context.DrawEllipse(DotBrush, null, ToScreen(sample), 1.6, 1.6);
        context.DrawEllipse(CurrentBrush, null, ToScreen(samples[^1]), 5, 5);
    }

    private static void DrawText(DrawingContext context, string text, Point at, double size, bool bold, double maxWidth = 0)
    {
        if (string.IsNullOrEmpty(text)) return;
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal), size, TextBrush, 1.0);
        if (maxWidth > 0) formatted.MaxTextWidth = maxWidth;
        context.DrawText(formatted, at);
    }
}
