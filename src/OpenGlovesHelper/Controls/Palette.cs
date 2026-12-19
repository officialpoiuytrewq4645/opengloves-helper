using System.Windows.Media;

namespace OpenGlovesHelper.Controls;

/// <summary>
/// Colours for the hand-drawn views (hand, sensor circles, splay fan, status pills), in a dark and a light set.
/// The views read these every time they draw, so switching theme only needs a redraw.
/// </summary>
public static class Palette
{
    public static bool IsDark { get; private set; } = true;

    public static Brush Panel { get; private set; } = Brushes.Transparent;     // background of a view's panels
    public static Brush Surface { get; private set; } = Brushes.Transparent;   // inside of bars and tracks
    public static Brush Text { get; private set; } = Brushes.Black;
    public static Brush Muted { get; private set; } = Brushes.Gray;            // secondary text
    public static Brush Palm { get; private set; } = Brushes.Gray;
    public static Brush Dim { get; private set; } = Brushes.Gray;              // fingers/buttons that are off
    public static Brush Dots { get; private set; } = Brushes.Blue;             // recent sensor samples
    public static Brush Live { get; private set; } = Brushes.Orange;           // the current reading
    public static Brush Good { get; private set; } = Brushes.Green;            // bars, "on"
    public static Brush GoodBand { get; private set; } = Brushes.Green;        // translucent green range
    public static Brush CaptureBand { get; private set; } = Brushes.Blue;      // translucent blue while capturing
    public static Brush ForceFeedback { get; private set; } = Brushes.Purple;
    public static Pen Guide { get; private set; } = new(Brushes.Gray, 1);      // dashed guide circle / bar outlines
    public static Pen Axis { get; private set; } = new(Brushes.Gray, 1);
    public static Pen Strong { get; private set; } = new(Brushes.Black, 2);    // ticks, centre marks
    public static Pen Outline { get; private set; } = new(Brushes.Gray, 1.5);  // solid outlines (hand, tracks)
    public static Pen FingerStroke { get; private set; } = new(Brushes.Green, 10); // splay fan fingers

    // status pills
    public static Brush PillGood { get; private set; } = Brushes.Green;
    public static Brush PillWarn { get; private set; } = Brushes.Yellow;
    public static Brush PillBad { get; private set; } = Brushes.Red;
    public static Brush PillNeutral { get; private set; } = Brushes.Gray;

    public static event Action? Changed;

    static Palette() => Apply(dark: true);

    public static void Apply(bool dark)
    {
        IsDark = dark;
        Panel = Solid(dark ? "#2B2D31" : "#F7F8FA");
        Surface = Solid(dark ? "#1E1F22" : "#FFFFFF");
        Text = Solid(dark ? "#E6E8EB" : "#333A44");
        Muted = Solid(dark ? "#9AA1AB" : "#6B7480");
        Palm = Solid(dark ? "#3A3D44" : "#E6E9EE");
        Dim = Solid(dark ? "#4A4F58" : "#C9CED6");
        Dots = Solid(dark ? "#904C8DFF" : "#702F6FEB");
        Live = Solid("#E85D2A");
        Good = Solid(dark ? "#3DC795" : "#3DB88C");
        GoodBand = Solid(dark ? "#553DC795" : "#553DB88C");
        CaptureBand = Solid(dark ? "#554C8DFF" : "#552F6FEB");
        ForceFeedback = Solid(dark ? "#B48CFF" : "#7A4FD6");
        Guide = DashedPen(dark ? "#6E7681" : "#AAB2BD", 1, dashed: true);
        Axis = DashedPen(dark ? "#3A3F45" : "#DDE2E8", 1, dashed: false);
        Strong = DashedPen(dark ? "#E6E8EB" : "#333A44", 2, dashed: false);
        Outline = DashedPen(dark ? "#6E7681" : "#AAB2BD", 1.5, dashed: false);
        var finger = new Pen(Good, 10) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        finger.Freeze();
        FingerStroke = finger;
        PillGood = Solid(dark ? "#1F4D38" : "#D6F5E3");
        PillWarn = Solid(dark ? "#5A4A1C" : "#FDEFC7");
        PillBad = Solid(dark ? "#5C2522" : "#FBDAD7");
        PillNeutral = Solid(dark ? "#3A3D44" : "#E3E7ED");
        Changed?.Invoke();
    }

    public static Brush Solid(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    public static Pen DashedPen(string hex, double width, bool dashed)
    {
        var pen = new Pen(Solid(hex), width);
        if (dashed) pen.DashStyle = DashStyles.Dash;
        pen.Freeze();
        return pen;
    }
}
