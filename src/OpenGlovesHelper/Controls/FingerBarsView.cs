using System.Globalization;
using System.Windows;
using System.Windows.Media;
using OpenGlovesHelper.Core.Model;

namespace OpenGlovesHelper.Controls;

/// <summary>
/// Live per-finger bars for gloves without sin/cos sensors (potentiometers, standard firmware): one row per finger,
/// the curl (input) in the first column and - when force feedback is on - what the game asks the servo for in the second.
/// </summary>
public sealed class FingerBarsView : FrameworkElement
{
    public float[] Curl { get; } = new float[5];          // 0..1 as sent to SteamVR
    public float[] ForceFeedback { get; } = new float[5]; // 0..1 (game value / 1000)
    public bool ShowForceFeedback { get; set; }
    public bool IsLive { get; set; }

    private const double RowHeight = 34, LabelWidth = 64, ValueWidth = 46, ColumnGap = 18, HeaderHeight = 22;

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 420 : availableSize.Width, HeaderHeight + RowHeight * 5 + 4);

    protected override void OnRender(DrawingContext context)
    {
        int columns = ShowForceFeedback ? 2 : 1;
        double barWidth = Math.Max(40, (RenderSize.Width - LabelWidth - columns * ValueWidth - (columns - 1) * ColumnGap) / columns);

        DrawText(context, "Finger", new Point(0, 0), 11.5, Palette.Muted);
        DrawText(context, "Input (curl)", new Point(LabelWidth, 0), 11.5, Palette.Muted);
        if (ShowForceFeedback) DrawText(context, "Force feedback (from the game)", new Point(LabelWidth + barWidth + ValueWidth + ColumnGap, 0), 11.5, Palette.Muted);

        for (int finger = 0; finger < 5; finger++)
        {
            double top = HeaderHeight + finger * RowHeight;
            DrawText(context, GloveFrame.FingerNames[finger], new Point(0, top + 7), 13, Palette.Text, bold: true);

            double left = LabelWidth;
            DrawBar(context, new Rect(left, top + 6, barWidth, RowHeight - 14), IsLive ? Curl[finger] : null, Palette.Good);

            if (ShowForceFeedback)
            {
                left += barWidth + ValueWidth + ColumnGap;
                DrawBar(context, new Rect(left, top + 6, barWidth, RowHeight - 14), ForceFeedback[finger], Palette.ForceFeedback);
            }
        }
    }

    private static void DrawBar(DrawingContext context, Rect bar, float? value, Brush fill)
    {
        context.DrawRoundedRectangle(Palette.Surface, Palette.Outline, bar, 4, 4);
        if (value is not { } amount) return;
        double width = Math.Clamp(amount, 0, 1) * bar.Width;
        if (width > 0.5) context.DrawRoundedRectangle(fill, null, new Rect(bar.Left, bar.Top, width, bar.Height), 4, 4);
        DrawText(context, $"{amount * 100:F0}%", new Point(bar.Right + 8, bar.Top + 1), 12.5, Palette.Text);
    }

    private static void DrawText(DrawingContext context, string text, Point at, double size, Brush brush, bool bold = false)
    {
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal), size, brush, 1.0);
        context.DrawText(formatted, at);
    }
}
