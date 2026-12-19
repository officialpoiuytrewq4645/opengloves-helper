using System;
using System.Linq;
using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Protocol;
using OpenGlovesHelper.Core.Settings;

namespace OpenGlovesHelper.Core.Processing;

/// <summary>
/// Turns a decoded (raw) frame into the frame sent to SteamVR: calibration range, invert, deadzone, filtering,
/// derived gestures and custom button mapping. All tunable live through <see cref="HandSettings"/>.
/// </summary>
public sealed class SignalProcessor
{
    private readonly ChannelFilter[] _curlFilters = NewFilters(5);

    private readonly ChannelFilter[] _jointFilters = NewFilters(20);

    private readonly ChannelFilter[] _splayFilters = NewFilters(5);

    private readonly ChannelFilter _joystickXFilter = new ChannelFilter();

    private readonly ChannelFilter _joystickYFilter = new ChannelFilter();

    private readonly ChannelFilter _triggerFilter = new ChannelFilter();

    private static ChannelFilter[] NewFilters(int count)
    {
        return (from _ in Enumerable.Range(0, count)
            select new ChannelFilter()).ToArray();
    }

    public GloveFrame Process(GloveFrame raw, HandSettings settings)
    {
        bool rangesInGlove = settings.GloveHasAppCalibration && !raw.IsRawSensorFrame;
        GloveFrame output = raw.Clone();
        long ticks = raw.TimestampTicks;
        for (int finger = 0; finger < 5; finger++)
        {
            ChannelSettings channel = ((rangesInGlove && !HasGloveCurlEnds(settings, finger)) ? Passthrough(settings.Curl[finger], bipolar: false) : settings.Curl[finger]);
            output.Curl[finger] = Unipolar(raw.Curl[finger], channel, _curlFilters[finger], ticks);
            if (raw.HasJointData)
            {
                for (int joint = 0; joint < 4; joint++)
                {
                    int index = finger * 4 + joint;
                    output.Joints[index] = Unipolar(raw.Joints[index], channel, _jointFilters[index], ticks);
                }
            }
            output.Splay[finger] = ((raw.HasSplay && settings.SplayEnabled) ? Bipolar(raw.Splay[finger], (rangesInGlove && !HasGloveSplayEnds(settings, finger)) ? Passthrough(settings.Splay[finger], bipolar: true) : settings.Splay[finger], _splayFilters[finger], ticks) : 0f);
        }
        if (!raw.HasJointData)
        {
            output.FillJointsFromCurl();
        }
        output.JoystickX = Bipolar(raw.JoystickX, settings.JoystickX, _joystickXFilter, ticks);
        output.JoystickY = Bipolar(raw.JoystickY, settings.JoystickY, _joystickYFilter, ticks);
        output.Trigger = Unipolar(raw.Trigger, settings.Trigger, _triggerFilter, ticks);
        if (raw.IsRawSensorFrame && settings.Raw.DeriveGestures)
        {
            DeriveRawGestures(output, settings);
        }
        output.Buttons = BuildButtons(raw, output, settings);
        output.Grip = (settings.AnalogGrip ? ((output.Curl[2] + output.Curl[3] + output.Curl[4]) / 3f) : (output.Buttons.HasFlag(GloveButtons.Grab) ? 1f : 0f));
        return output;
    }

    private static void DeriveRawGestures(GloveFrame output, HandSettings settings)
    {
        float index = output.Curl[1];
        output.Trigger = ((index > 0.5f) ? ((index - 0.5f) * 2f) : 0f);
        if (index > 0.5f)
        {
            output.RawValues["I"] = 1;
        }
        if ((output.Curl[1] + output.Curl[2] + output.Curl[3] + output.Curl[4]) / 4f > settings.GrabThreshold)
        {
            output.RawValues["L"] = 1;
        }
        if ((output.Curl[0] + output.Curl[1]) / 2f > settings.PinchThreshold)
        {
            output.RawValues["M"] = 1;
        }
    }

    private static GloveButtons BuildButtons(GloveFrame raw, GloveFrame processed, HandSettings settings)
    {
        GloveButtons buttons = (settings.UseFirmwareButtons ? raw.Buttons : GloveButtons.None);
        if (processed.RawValues.ContainsKey("I") && raw.IsRawSensorFrame && settings.Raw.DeriveGestures)
        {
            buttons |= GloveButtons.TriggerClick;
        }
        if (processed.RawValues.ContainsKey("L") && raw.IsRawSensorFrame && settings.Raw.DeriveGestures)
        {
            buttons |= GloveButtons.Grab;
        }
        if (processed.RawValues.ContainsKey("M") && raw.IsRawSensorFrame && settings.Raw.DeriveGestures)
        {
            buttons |= GloveButtons.Pinch;
        }
        if (settings.DeriveGrab)
        {
            buttons &= ~GloveButtons.Grab;
            if ((processed.Curl[1] + processed.Curl[2] + processed.Curl[3] + processed.Curl[4]) / 4f >= settings.GrabThreshold)
            {
                buttons |= GloveButtons.Grab;
            }
        }
        if (settings.DerivePinch)
        {
            buttons &= ~GloveButtons.Pinch;
            if (processed.Curl[0] >= settings.PinchThreshold && processed.Curl[1] >= settings.PinchThreshold)
            {
                buttons |= GloveButtons.Pinch;
            }
        }
        if (!settings.CalibrateButtonDoesPose)
        {
            buttons &= ~GloveButtons.Calibrate;
        }
        foreach (ButtonMapping mapping in settings.ButtonMappings)
        {
            if (!string.IsNullOrWhiteSpace(mapping.SourceKey) && raw.RawValues.TryGetValue(mapping.SourceKey, out var value) && value >= mapping.Threshold)
            {
                buttons |= mapping.Target;
            }
        }
        return buttons;
    }

    private static bool HasGloveCurlEnds(HandSettings settings, int finger)
    {
        if (settings.GloveCurlOpen.Length == 5 && settings.GloveCurlClosed.Length == 5 && settings.GloveCurlOpen[finger].HasValue)
        {
            return settings.GloveCurlClosed[finger].HasValue;
        }
        return false;
    }

    private static bool HasGloveSplayEnds(HandSettings settings, int finger)
    {
        if (settings.GloveSplayMin.Length == 5 && settings.GloveSplayMax.Length == 5 && settings.GloveSplayCenter.Length == 5 && settings.GloveSplayMin[finger].HasValue && settings.GloveSplayMax[finger].HasValue)
        {
            return settings.GloveSplayCenter[finger].HasValue;
        }
        return false;
    }

    public static void UndoGloveCurlRange(GloveFrame raw, HandSettings settings)
    {
        if (!settings.GloveHasAppCalibration || raw.IsRawSensorFrame)
        {
            return;
        }
        for (int finger2 = 0; finger2 < 5; finger2++)
        {
            if (!HasGloveCurlEnds(settings, finger2))
            {
                continue;
            }
            float open = settings.GloveCurlOpen[finger2].Value;
            float closed = settings.GloveCurlClosed[finger2].Value;
            raw.Curl[finger2] = open + raw.Curl[finger2] * (closed - open);
            if (raw.HasJointData)
            {
                for (int joint = 0; joint < 4; joint++)
                {
                    raw.Joints[finger2 * 4 + joint] = open + raw.Joints[finger2 * 4 + joint] * (closed - open);
                }
            }
        }
        if (!raw.HasSplay)
        {
            return;
        }
        for (int finger = 0; finger < 5; finger++)
        {
            if (HasGloveSplayEnds(settings, finger))
            {
                float min = settings.GloveSplayMin[finger].Value;
                float max = settings.GloveSplayMax[finger].Value;
                float center = settings.GloveSplayCenter[finger].Value;
                float value = raw.Splay[finger];
                raw.Splay[finger] = ((value >= 0f) ? (center + value * (max - center)) : (center + value * (center - min)));
            }
        }
    }

    private static ChannelSettings Passthrough(ChannelSettings channel, bool bipolar)
    {
        return new ChannelSettings
        {
            Min = (bipolar ? (-1f) : 0f),
            Max = 1f,
            Invert = (bipolar && channel.Invert),
            Filter = channel.Filter,
            SmoothingStrength = channel.SmoothingStrength,
            OneEuroMinCutoff = channel.OneEuroMinCutoff,
            OneEuroBeta = channel.OneEuroBeta,
            MedianWindow = channel.MedianWindow,
            Deadzone = channel.Deadzone
        };
    }

    private static float Unipolar(float value, ChannelSettings channel, ChannelFilter filter, long ticks)
    {
        float range = channel.Max - channel.Min;
        float normalised = ((Math.Abs(range) < 1E-05f) ? value : ((value - channel.Min) / range));
        if (channel.Invert)
        {
            normalised = 1f - normalised;
        }
        if (normalised < channel.Deadzone)
        {
            normalised = 0f;
        }
        return Math.Clamp(filter.Apply(Math.Clamp(normalised, 0f, 1f), channel, ticks), 0f, 1f);
    }

    private static float Bipolar(float value, ChannelSettings channel, ChannelFilter filter, long ticks)
    {
        // two-sided: each side of the centre is scaled separately, so left and right travel don't have to match
        float normalised;
        if (channel.Center is { } center && channel.Max > center && center > channel.Min)
        {
            normalised = value >= center ? (value - center) / (channel.Max - center) : (value - center) / (center - channel.Min);
        }
        else
        {
            float range = channel.Max - channel.Min;
            normalised = Math.Abs(range) < 1E-05f ? value : (value - channel.Min) / range * 2f - 1f;
        }
        if (channel.Invert)
        {
            normalised = 0f - normalised;
        }
        if (Math.Abs(normalised) < channel.Deadzone)
        {
            normalised = 0f;
        }
        return Math.Clamp(filter.Apply(Math.Clamp(normalised, -1f, 1f), channel, ticks), -1f, 1f);
    }
}
