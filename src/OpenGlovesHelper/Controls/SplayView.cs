using System;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using OpenGlovesHelper.Core.Model;

namespace OpenGlovesHelper.Controls;

/// <summary>
/// Splay calibration view: a top-down fan of the five fingers (output splay) on the left, and per finger a track
/// showing the raw splay reading with its captured range, centre and live position.
/// </summary>
public sealed class SplayView : FrameworkElement
{
    public sealed class FingerState
    {
        public float? RawValue { get; set; } // -1..1 before calibration

        public float? Output { get; set; } // -1..1 after calibration

        public float Min { get; set; } = -1f;


        public float Max { get; set; } = 1f;


        public float? Center { get; set; }

        public (float Min, float Max)? Capturing { get; set; }
    }

    private static readonly Brush PanelBrush = Frozen(Color.FromRgb(247, 248, 250));

    private static readonly Brush TextBrush = Frozen(Color.FromRgb(51, 58, 68));

    private static readonly Brush RangeBrush = Frozen(Color.FromArgb(85, 61, 184, 140));

    private static readonly Brush CaptureBrush = Frozen(Color.FromArgb(85, 47, 111, 235));

    private static readonly Brush LiveBrush = Frozen(Color.FromRgb(232, 93, 42));

    private static readonly Pen TrackPen = FrozenPen(Color.FromRgb(170, 178, 189), 1.5);

    private static readonly Pen CenterPen = FrozenPen(Color.FromRgb(51, 58, 68), 2.0);

    private static readonly Pen FingerPen = new Pen(Frozen(Color.FromRgb(61, 184, 140)), 10.0)
    {
        StartLineCap = PenLineCap.Round,
        EndLineCap = PenLineCap.Round
    };

    private static readonly Pen NeutralPen = FrozenPen(Color.FromRgb(221, 226, 232), 1.0);

    public FingerState[] Fingers { get; } = (from _ in Enumerable.Range(0, 5)
        select new FingerState()).ToArray();


    public bool IsRightHand { get; set; } = true;


    private static SolidColorBrush Frozen(Color color)
    {
        SolidColorBrush solidColorBrush = new SolidColorBrush(color);
        solidColorBrush.Freeze();
        return solidColorBrush;
    }

    private static Pen FrozenPen(Color color, double width)
    {
        Pen pen = new Pen(new SolidColorBrush(color), width);
        pen.Freeze();
        return pen;
    }

    protected override void OnRender(DrawingContext context)
    {
        double fanWidth = Math.Min(base.RenderSize.Width * 0.38, base.RenderSize.Height * 1.1);
        Rect fanArea = new Rect(0.0, 0.0, fanWidth, base.RenderSize.Height);
        context.DrawRoundedRectangle(PanelBrush, null, fanArea, 6.0, 6.0);
        DrawFan(context, fanArea);
        double trackLeft = fanWidth + 12.0;
        double rowHeight = base.RenderSize.Height / 5.0;
        for (int finger = 0; finger < 5; finger++)
        {
            DrawTrack(context, new Rect(trackLeft, (double)finger * rowHeight, base.RenderSize.Width - trackLeft, rowHeight), finger);
        }
    }

    // top-down hand: knuckles along the bottom, fingers fanning out; the neutral direction is drawn faintly
    private void DrawFan(DrawingContext context, Rect area)
    {
        double mirror = (IsRightHand ? 1 : (-1));
        double length = Math.Min(area.Height * 0.6, area.Width * 0.6);
        double[] baseX = new double[5] { -0.28, -0.16, 0.02, 0.18, 0.32 };
        double[] neutralDegrees = new double[5] { -30.0, -6.0, 0.0, 6.0, 12.0 };
        for (int finger = 0; finger < 5; finger++)
        {
            Point root = new Point(area.Left + area.Width * (0.5 + baseX[finger] * mirror), area.Bottom - area.Height * ((finger == 0) ? 0.18 : 0.12));
            double neutral = neutralDegrees[finger] * mirror;
            context.DrawLine(NeutralPen, root, Tip(root, neutral, length * ((finger == 0) ? 0.55 : 1.0)));
            float? output = Fingers[finger].Output;
            if (output.HasValue)
            {
                float splay = output.GetValueOrDefault();
                Point tip = Tip(root, neutral + (double)splay * 20.0 * mirror, length * ((finger == 0) ? 0.55 : 1.0));
                context.DrawLine(FingerPen, root, tip);
            }
        }
        DrawText(context, "Top view (output)", new Point(area.Left + 8.0, area.Top + 6.0), 12.0, bold: true);
    }

    private static Point Tip(Point root, double degrees, double length)
    {
        double radians = degrees * Math.PI / 180.0;
        return new Point(root.X + Math.Sin(radians) * length, root.Y - Math.Cos(radians) * length);
    }

    private void DrawTrack(DrawingContext context, Rect row, int finger)
    {
        FingerState state = Fingers[finger];
        DrawText(context, GloveFrame.FingerNames[finger], new Point(row.Left, row.Top + 4.0), 12.5, bold: true);
        float? output2 = state.Output;
        object text;
        if (output2.HasValue)
        {
            float output = output2.GetValueOrDefault();
            text = $"{output:+0.00;-0.00}";
        }
        else
        {
            text = "-";
        }
        DrawText(context, (string)text, new Point(row.Right - 44.0, row.Top + 4.0), 12.0, bold: false);
        double trackTop = row.Top + 26.0;
        Rect track = new Rect(row.Left, trackTop, row.Width - 8.0, 14.0);
        float low = Math.Min(-1f, Math.Min(state.Min, state.Capturing?.Min ?? 0f));
        float high = Math.Max(1f, Math.Max(state.Max, state.Capturing?.Max ?? 0f));
        output2 = state.RawValue;
        if (output2.HasValue)
        {
            float current = output2.GetValueOrDefault();
            float num = Math.Min(low, current);
            float num2 = Math.Max(high, current);
            high = num2;
            low = num;
        }
        context.DrawRoundedRectangle(Brushes.White, TrackPen, track, 7.0, 7.0);
        context.DrawRectangle(RangeBrush, null, new Rect(ToX(state.Min), track.Top, Math.Max(0.0, ToX(state.Max) - ToX(state.Min)), track.Height));
        (float, float)? capturing2 = state.Capturing;
        if (capturing2.HasValue)
        {
            (float, float) capturing = capturing2.GetValueOrDefault();
            context.DrawRectangle(CaptureBrush, null, new Rect(ToX(capturing.Item1), track.Top, Math.Max(0.0, ToX(capturing.Item2) - ToX(capturing.Item1)), track.Height));
        }
        float center = state.Center ?? ((state.Min + state.Max) / 2f);
        context.DrawLine(CenterPen, new Point(ToX(center), track.Top - 4.0), new Point(ToX(center), track.Bottom + 4.0));
        output2 = state.RawValue;
        if (output2.HasValue)
        {
            float value2 = output2.GetValueOrDefault();
            context.DrawEllipse(LiveBrush, null, new Point(ToX(value2), track.Top + track.Height / 2.0), 6.0, 6.0);
        }
        capturing2 = state.Capturing;
        object obj;
        if (capturing2.HasValue)
        {
            (float, float) progress = capturing2.GetValueOrDefault();
            obj = $"capturing {progress.Item1:F2} … {progress.Item2:F2}";
        }
        else
        {
            obj = $"range {state.Min:F2} … {state.Max:F2}, centre {(state.Center is { } centre ? centre.ToString("F2", CultureInfo.InvariantCulture) : "not set (midpoint)")}";
        }
        string label = (string)obj;
        DrawText(context, label, new Point(row.Left, track.Bottom + 4.0), 10.5, bold: false);
        double ToX(float value)
        {
            return track.Left + (double)((value - low) / (high - low)) * track.Width;
        }
    }

    private static void DrawText(DrawingContext context, string text, Point at, double size, bool bold)
    {
        FormattedText formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal), size, TextBrush, 1.0);
        context.DrawText(formatted, at);
    }
}
