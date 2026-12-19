using System.Globalization;
using System.Windows;
using System.Windows.Media;
using OpenGlovesHelper.Core;
using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Protocol;

namespace OpenGlovesHelper.Controls;

/// <summary>2D hand diagram: fingers bend with curl, fan out with splay; joystick, trigger and buttons below.</summary>
public sealed class HandVisual : FrameworkElement
{
    private static readonly Brush PalmBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xE6, 0xE9, 0xEE)));
    private static readonly Brush TextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x33, 0x3A, 0x44)));
    private static readonly Brush DimBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xC9, 0xCE, 0xD6)));
    private static readonly Brush OnBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x2E, 0xB8, 0x72)));
    private static readonly Pen OutlinePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xAA, 0xB2, 0xBD)), 1.5));

    private static readonly double[] FingerBaseX = [-0.50, -0.36, -0.06, 0.22, 0.48];
    private static readonly double[][] SegmentLengths =
    [
        [0.30, 0.26, 0.22],
        [0.42, 0.26, 0.20],
        [0.46, 0.29, 0.21],
        [0.43, 0.27, 0.20],
        [0.34, 0.21, 0.17],
    ];

    public GloveFrame? Frame { get; set; }
    public HandSide Hand { get; set; } = HandSide.Right;
    public bool IsLive { get; set; }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    protected override void OnRender(DrawingContext context) => Draw(context, new Rect(RenderSize), Frame, Hand, IsLive);

    public static void Draw(DrawingContext context, Rect bounds, GloveFrame? frame, HandSide hand, bool isLive)
    {
        double handHeight = bounds.Height * 0.78;
        double scale = Math.Min(bounds.Width / 2.0, handHeight / 2.1);
        if (scale <= 0) return;

        var origin = new Point(bounds.Left + bounds.Width / 2, bounds.Top + handHeight * 0.95);
        double mirror = hand == HandSide.Left ? -1 : 1;

        Point ToScreen(double x, double y) => new(origin.X + x * scale * mirror, origin.Y - y * scale);

        // palm
        var palm = new Rect(ToScreen(-0.56, 0.97), ToScreen(0.64, 0.0));
        context.DrawRoundedRectangle(PalmBrush, OutlinePen, palm, 0.18 * scale, 0.18 * scale);

        for (int finger = 0; finger < 5; finger++)
        {
            bool isThumb = finger == 0;
            double baseX = FingerBaseX[finger];
            double baseY = isThumb ? 0.40 : 0.95;
            double splay = frame?.HasSplay == true ? frame.Splay[finger] : 0;

            // angles in radians, 0 = straight up; thumb points outwards
            double angle = (isThumb ? -0.9 : (finger - 2) * 0.10) + splay * 0.25;
            var point = new Point(baseX, baseY);

            for (int segment = 0; segment < 3; segment++)
            {
                float jointCurl = frame == null ? 0 : frame.Joints[finger * 4 + Math.Min(segment, 3)];
                // curl folds the finger toward the viewer: shorten the projected segment and bend it inwards
                angle += (isThumb ? 0.55 : 0.18) * jointCurl;
                double length = SegmentLengths[finger][segment] * (1.0 - 0.75 * jointCurl);

                var next = new Point(point.X + Math.Sin(angle) * length, point.Y + Math.Cos(angle) * length);
                var pen = new Pen(CurlBrush(frame?.Curl[finger] ?? 0, isLive), 0.15 * scale * (isThumb ? 1.1 : 1.0))
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                };
                context.DrawLine(pen, ToScreen(point.X, point.Y), ToScreen(next.X, next.Y));
                point = next;
            }

            var labelPoint = ToScreen(isThumb ? -0.36 : baseX, isThumb ? 0.30 : 0.80);
            var percentage = new FormattedText(
                frame == null ? "-" : $"{frame.Curl[finger] * 100:F0}",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface("Segoe UI"),
                Math.Max(8, 0.11 * scale),
                TextBrush,
                1.0);
            context.DrawText(percentage, new Point(labelPoint.X - percentage.Width / 2, labelPoint.Y));
        }

        DrawControls(context, new Rect(bounds.Left, bounds.Top + handHeight, bounds.Width, bounds.Height - handHeight), frame, isLive);
    }

    private static void DrawControls(DrawingContext context, Rect area, GloveFrame? frame, bool isLive)
    {
        if (area.Height < 20) return;
        double size = Math.Min(area.Height * 0.8, 60);
        var center = new Point(area.Left + size / 2 + 8, area.Top + area.Height / 2);

        // joystick
        context.DrawEllipse(PalmBrush, OutlinePen, center, size / 2, size / 2);
        if (frame != null)
        {
            var dot = new Point(center.X + frame.JoystickX * size / 2, center.Y - frame.JoystickY * size / 2);
            context.DrawEllipse(frame.Buttons.HasFlag(GloveButtons.JoystickClick) ? OnBrush : TextBrush, null, dot, 5, 5);
        }

        // trigger bar
        var triggerRect = new Rect(center.X + size / 2 + 12, area.Top + area.Height / 2 - size / 2, 14, size);
        context.DrawRectangle(PalmBrush, OutlinePen, triggerRect);
        if (frame != null)
        {
            double fill = Math.Clamp(frame.Trigger, 0, 1) * triggerRect.Height;
            context.DrawRectangle(frame.Buttons.HasFlag(GloveButtons.TriggerClick) ? OnBrush : CurlBrush(frame.Trigger, isLive), null,
                new Rect(triggerRect.Left, triggerRect.Bottom - fill, triggerRect.Width, fill));
        }

        // button chips
        var buttons = new (string Label, GloveButtons Flag)[]
        {
            ("A", GloveButtons.AClick), ("B", GloveButtons.BClick), ("Grab", GloveButtons.Grab), ("Pinch", GloveButtons.Pinch),
            ("Menu", GloveButtons.Menu), ("Cal", GloveButtons.Calibrate),
        };
        double x = triggerRect.Right + 14;
        double y = area.Top + area.Height / 2 - 11;
        foreach (var (label, flag) in buttons)
        {
            bool on = frame?.Buttons.HasFlag(flag) == true;
            var text = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI Semibold"), 11,
                on ? Brushes.White : TextBrush, 1.0);
            var chip = new Rect(x, y, text.Width + 14, 22);
            if (chip.Right > area.Right) break;
            context.DrawRoundedRectangle(on ? OnBrush : DimBrush, null, chip, 11, 11);
            context.DrawText(text, new Point(x + 7, y + 3));
            x = chip.Right + 6;
        }
    }

    private static Brush CurlBrush(float curl, bool isLive)
    {
        if (!isLive) return DimBrush;
        // teal (open) -> amber (closed)
        byte red = (byte)(0x3D + (0xF5 - 0x3D) * curl);
        byte green = (byte)(0xC8 + (0xA6 - 0xC8) * curl);
        byte blue = (byte)(0xD6 + (0x23 - 0xD6) * curl);
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
