using System.Text.Json;
using System.Text.Json.Serialization;
using OpenGlovesHelper.Core.Connections;
using OpenGlovesHelper.Core.Protocol;

namespace OpenGlovesHelper.Core.Settings;

public enum FilterType
{
    None,
    Smoothing, // exponential moving average
    OneEuro, // smooth when still, responsive when moving
    Median, // kills single-sample spikes
}

public sealed class ChannelSettings
{
    // Calibration range in normalised source units (curls 0..1, splay/joystick -1..1).
    public float Min { get; set; }
    public float Max { get; set; } = 1f;
    public bool Invert { get; set; }

    // Two-sided channels (splay): the neutral point. Each side of it is scaled separately, so left and right
    // travel don't have to match. Null = halfway between Min and Max.
    public float? Center { get; set; }

    public FilterType Filter { get; set; } = FilterType.None;
    public float SmoothingStrength { get; set; } = 0.5f; // 0..0.99
    public float OneEuroMinCutoff { get; set; } = 1.0f; // Hz, lower = smoother at rest
    public float OneEuroBeta { get; set; } = 0.05f; // higher = less lag when moving
    public int MedianWindow { get; set; } = 5;

    public float Deadzone { get; set; }

    public static ChannelSettings Unipolar() => new() { Min = 0f, Max = 1f };
    public static ChannelSettings Bipolar() => new() { Min = -1f, Max = 1f };
}

public sealed class ButtonMapping
{
    // Alpha key from the firmware, e.g. "Q" or "(XA)". Valueless keys are "pressed" when present.
    public string SourceKey { get; set; } = "";

    public GloveButtons Target { get; set; } = GloveButtons.AClick;

    // For keys that carry a value: pressed when value >= threshold (raw units).
    public int Threshold { get; set; } = 1;
}

/// <summary>Firmware raw mode: the glove sends unprocessed Hall readings and the helper does the sin/cos maths.</summary>
public sealed class RawSensorSettings
{
    // Ask the glove for raw data (command "ZRaw 1"). Needs the OpenGloves Helper firmware.
    public bool Enabled { get; set; }

    public int MedianWindow { get; set; } = 1; // packets are slow: a median here adds a lot of lag (see GloveSim)

    // Sensor min/max are learned continuously; lock them once learned so a glitch can't stretch them.
    public bool LockSensorRange { get; set; }
    public int[] SinMin { get; set; } = Filled(int.MaxValue);
    public int[] SinMax { get; set; } = Filled(int.MinValue);
    public int[] CosMin { get; set; } = Filled(int.MaxValue);
    public int[] CosMax { get; set; } = Filled(int.MinValue);

    // Set by Fit sensor circles when a finger covers less than a full turn: the middle of the part of the circle
    // the finger never reaches (radians). The angle is measured from there, so no turn counting is needed and a
    // glitch can only cause a momentary error. Null = count turns (fingers that do a full turn or more).
    public double?[] WrapAngle { get; set; } = new double?[5];

    // Sensor angle (radians) at Set open / Set closed. With both, the travel arc between them defines the gap.
    public double?[] OpenAngle { get; set; } = new double?[5];
    public double?[] ClosedAngle { get; set; } = new double?[5];

    // Raw packets carry no gesture buttons: derive trigger/grab/pinch from curl like the firmware does.
    public bool DeriveGestures { get; set; } = true;

    // Set by Fit sensor circles: tilt between the two channels (radians). Sensors that aren't exactly a quarter turn
    // apart in the field trace a tilted ellipse; this is removed before the angle is taken. 0 = upright.
    public double[] Phase { get; set; } = new double[5];

    // Set by Fit sensor circles for a finger whose readings go all the way round: the point (in fitted unit-circle
    // coordinates) the angle and turns are measured around - the spot deepest inside the loop, furthest from every
    // reading. A dented loop can pass close to the ellipse's own centre and lose a turn there; it can't near this one.
    // Null = the ellipse centre (fingers that only cover part of a turn).
    public double?[] TurnCentreSin { get; set; } = new double?[5];
    public double?[] TurnCentreCos { get; set; } = new double?[5];

    private static int[] Filled(int value) => Enumerable.Repeat(value, 5).ToArray();

    public void EnsureSize()
    {
        if (SinMin.Length != 5) SinMin = Filled(int.MaxValue);
        if (SinMax.Length != 5) SinMax = Filled(int.MinValue);
        if (CosMin.Length != 5) CosMin = Filled(int.MaxValue);
        if (CosMax.Length != 5) CosMax = Filled(int.MinValue);
        if (WrapAngle.Length != 5) WrapAngle = new double?[5];
        if (OpenAngle.Length != 5) OpenAngle = new double?[5];
        if (ClosedAngle.Length != 5) ClosedAngle = new double?[5];
        if (Phase.Length != 5) Phase = new double[5];
        if (TurnCentreSin.Length != 5) TurnCentreSin = new double?[5];
        if (TurnCentreCos.Length != 5) TurnCentreCos = new double?[5];
    }
}

public sealed class HandSettings
{
    public bool Enabled { get; set; } = true;

    public ConnectionType Connection { get; set; } = ConnectionType.None;
    public string SerialPort { get; set; } = "";
    public int BaudRate { get; set; } = 115200;
    public bool AssertDtr { get; set; }
    public bool AssertRts { get; set; }
    public string BleName { get; set; } = "";
    public string BluetoothName { get; set; } = "";
    public string ReplayPath { get; set; } = "";

    public int MaxAnalogValue { get; set; } = 4095;

    // Upstream behaviour: write "\n" back after every packet. Firmware built with force feedback blocks for up to a
    // second per loop waiting for it (Serial.readBytesUntil) - leave on unless you know your firmware doesn't need it.
    public bool KeepAliveNewline { get; set; } = true;

    public bool ForceFeedbackEnabled { get; set; }
    public bool HapticsEnabled { get; set; }

    // Seconds without a packet before the glove is reported disconnected to SteamVR.
    public float StaleTimeoutSeconds { get; set; } = 2f; // Bluetooth links pause for a few hundred ms now and then

    public ChannelSettings[] Curl { get; set; } = Enumerable.Range(0, 5).Select(_ => ChannelSettings.Unipolar()).ToArray();
    // The full range of motion from the last range capture (Curl Min/Max become narrower when Set open/closed is used;
    // clearing the set positions goes back to this).
    public float?[] CurlFullMin { get; set; } = new float?[5];
    public float?[] CurlFullMax { get; set; } = new float?[5];
    // Off for gloves without splay sensors (or magnets): splay is sent as neutral.
    public bool SplayEnabled { get; set; } = true;

    // The glove has this app's calibration (Apply calibration to glove) and sends finished values: in glove mode the
    // curl/splay ranges here are not applied again (filters still are).
    public bool GloveHasAppCalibration { get; set; }

    // The curl open/closed ends (raw-mode units) as last sent to the glove. Glove values are mapped back through these
    // so later edits (invert, Set open/closed, Min/Max) still apply live without re-applying.
    public float?[] GloveCurlOpen { get; set; } = new float?[5];
    public float?[] GloveCurlClosed { get; set; } = new float?[5];

    // Same for splay (-1..1 raw units): min, centre, max as sent to the glove.
    public float?[] GloveSplayMin { get; set; } = new float?[5];
    public float?[] GloveSplayCenter { get; set; } = new float?[5];
    public float?[] GloveSplayMax { get; set; } = new float?[5];

    public ChannelSettings[] Splay { get; set; } = Enumerable.Range(0, 5).Select(_ => ChannelSettings.Bipolar()).ToArray();
    public ChannelSettings JoystickX { get; set; } = ChannelSettings.Bipolar();
    public ChannelSettings JoystickY { get; set; } = ChannelSettings.Bipolar();
    public ChannelSettings Trigger { get; set; } = ChannelSettings.Unipolar();

    public bool UseFirmwareButtons { get; set; } = true;
    public bool DeriveGrab { get; set; }
    public float GrabThreshold { get; set; } = 0.5f; // firmware gesture threshold
    public bool DerivePinch { get; set; }
    public float PinchThreshold { get; set; } = 0.5f;
    public bool AnalogGrip { get; set; }

    // The glove's calibrate button (O) also starts/finishes the VR hand-position calibration (original behaviour).
    public bool CalibrateButtonDoesPose { get; set; } = true;

    // Serial of the tracker/controller pinned on the Pose tab ("" = automatic). SteamVR device numbers change between
    // sessions, so the helper finds it by serial and pins it again whenever SteamVR or the driver restarts.
    public string TrackerSerial { get; set; } = "";

    public List<ButtonMapping> ButtonMappings { get; set; } = [];

    public RawSensorSettings Raw { get; set; } = new();
}

/// <summary>Where the setup window was left, so it can carry on from there (bench testing skips the tracker step).</summary>
public sealed class SetupProgress
{
    public int LastStep { get; set; }
    public bool Finished { get; set; }
}

public enum AppTheme
{
    Dark,
    Light,
}

public sealed class AppSettings
{
    public AppTheme Theme { get; set; } = AppTheme.Dark;

    // Advanced view: every tab and control. Off = Home + Settings, with setup doing the rest.
    public bool AdvancedView { get; set; }

    // "I'll try it later" on the helper-firmware suggestion hides it until then
    public DateTime? FirmwareTipSnoozedUntil { get; set; }

    public SetupProgress Setup { get; set; } = new();

    public HandSettings Left { get; set; } = new();
    public HandSettings Right { get; set; } = new();

    public bool StartHiddenInTray { get; set; }
    public bool LaunchWithSteamVr { get; set; } = true;
    public bool ExitWithSteamVr { get; set; } = true;
    public bool LegacyPipesEnabled { get; set; } = true;
    public bool VrStatusOverlay { get; set; } = true;

    // The controllers the gloves track from stop being hands in SteamVR (the driver sets their role hint to opt out),
    // so games take the hands - fingers included - from the gloves. Needs the tracker pinned on the Pose tab.
    public bool HideHandControllers { get; set; }

    public HandSettings For(HandSide hand) => hand == HandSide.Left ? Left : Right;
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenGlovesHelper");

    public static string DefaultPath => Path.Combine(DefaultDirectory, "settings.json");

    public static AppSettings Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options) ?? new AppSettings();
        }
        catch (Exception exception)
        {
            Log.Warn($"Settings file unreadable, using defaults: {exception.Message}");
            try
            {
                File.Copy(path, path + ".broken", true);
            }
            catch
            {
                // best effort backup
            }
        }

        return new AppSettings();
    }

    public static void Save(AppSettings settings, string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, Serialize(settings));
        File.Move(temp, path, true);
    }

    public static string Serialize(AppSettings settings) => JsonSerializer.Serialize(settings, Options);
}
