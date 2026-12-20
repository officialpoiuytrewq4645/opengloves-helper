using System.Globalization;
using OpenGlovesHelper.Controls;
using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Session;
using OpenGlovesHelper.Core.Settings;

namespace OpenGlovesHelper;

/// <summary>Fills the live finger views (sensor circles, bars) from a hand session - shared by the main window and setup.</summary>
public static class LiveViews
{
    /// <summary>Sensor circles for gloves sending raw sin/cos (OpenGloves Helper firmware in raw mode).</summary>
    public static void FillCircles(HandSession session, CalibrationView view, GloveFrame? latestRaw, GloveFrame? processed)
    {
        RawSensorSettings raw = session.Settings.Raw;
        raw.EnsureSize();
        bool rawActive = session.RawModeActive;
        view.ShowCircles = rawActive;
        for (int finger = 0; finger < 5; finger++)
        {
            var state = view.Fingers[finger];
            state.Samples = rawActive ? session.Mixer.GetRecentSamples(finger, 600) : [];
            state.Phase = raw.Phase[finger];
            state.Calibration = raw.SinMax[finger] > raw.SinMin[finger] && raw.CosMax[finger] > raw.CosMin[finger]
                ? ((raw.SinMin[finger] + raw.SinMax[finger]) / 2.0, (raw.SinMax[finger] - raw.SinMin[finger]) / 2.0,
                   (raw.CosMin[finger] + raw.CosMax[finger]) / 2.0, (raw.CosMax[finger] - raw.CosMin[finger]) / 2.0)
                : null;
            state.Curl = processed?.Curl[finger];
            state.RawCurl = latestRaw?.Curl[finger];

            ChannelSettings channel = session.Settings.Curl[finger];
            (state.FullMin, state.FullMax) = session.FullRange(finger);
            (state.Open, state.Closed) = channel.Invert ? (channel.Max, channel.Min) : (channel.Min, channel.Max);

            string unit = rawActive ? " turns" : "";
            string method = !rawActive ? "" : raw.LockSensorRange ? "\ncircle locked" : "\ncircle learning";
            state.RangeText = session.AutoRangeProgress(finger) is { } progress
                ? string.Create(CultureInfo.InvariantCulture, $"capturing {progress.Min:F2} → {progress.Max:F2}{unit}")
                : string.Create(CultureInfo.InvariantCulture, $"range {channel.Min:F2} → {channel.Max:F2}{unit}") + method;
        }

        view.InvalidateVisual();
    }

    /// <summary>A bar per finger (+ force feedback column when it's on) for everything else.</summary>
    public static void FillBars(HandSession session, FingerBarsView view, GloveFrame? processed)
    {
        view.IsLive = session.GloveLive && processed != null;
        view.ShowForceFeedback = session.Settings.ForceFeedbackEnabled;
        bool recentForceFeedback = session.LastForceFeedback != null && DateTime.UtcNow - session.LastForceFeedbackTime < TimeSpan.FromSeconds(5);
        for (int finger = 0; finger < 5; finger++)
        {
            view.Curl[finger] = processed?.Curl[finger] ?? 0;
            view.ForceFeedback[finger] = recentForceFeedback ? session.LastForceFeedback![finger] / 1000f : 0;
        }

        view.InvalidateVisual();
    }

    /// <summary>Shows circles when the glove sends sin/cos, bars otherwise.</summary>
    public static void Fill(HandSession session, CalibrationView circles, FingerBarsView bars)
    {
        var latest = session.History.Latest;
        bool showCircles = session.RawModeActive;
        circles.Visibility = showCircles ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        bars.Visibility = showCircles ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
        if (showCircles) FillCircles(session, circles, latest?.Raw, latest?.Processed);
        else FillBars(session, bars, latest?.Processed);
    }

    public static string FirmwareText(HandSession session) => session.Firmware switch
    {
        GloveFirmware.HelperFirmware => "Firmware: OpenGloves Helper firmware" +
            (System.Text.RegularExpressions.Regex.Match(session.GloveInfo ?? "", @"fw=(\S+)") is { Success: true } version ? $" {version.Groups[1].Value}" : ""),
        GloveFirmware.Standard => "Firmware: standard LucidGloves firmware" + session.Settings.MaxAnalogValue switch
        {
            HandSession.NanoAnalogMax => " (values 0-1023, Arduino)",
            HandSession.Esp32AnalogMax => " (values 0-4095, ESP32)",
            var custom => $" (values 0-{custom})",
        },
        _ => session.GloveLive ? "Firmware: checking…" : "",
    };
}
