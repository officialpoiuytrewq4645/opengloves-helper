using OpenGlovesHelper.Core.Protocol;

namespace OpenGlovesHelper.Core.Model;

/// <summary>
/// One sample of hand state, normalised: curls/trigger/grip 0..1, joystick and splay -1..1.
/// </summary>
public sealed class GloveFrame
{
    public const int FingerCount = 5;
    public const int JointCount = 4;

    public static readonly string[] FingerNames = ["Thumb", "Index", "Middle", "Ring", "Pinky"];

    public float[] Curl { get; } = new float[FingerCount];

    // Per-joint flexion [finger * 4 + joint]. Filled from Curl unless the source sends individual joints.
    public float[] Joints { get; } = new float[FingerCount * JointCount];
    public bool HasJointData { get; set; }

    public float[] Splay { get; } = new float[FingerCount];
    public bool HasSplay { get; set; }

    public float JoystickX { get; set; }
    public float JoystickY { get; set; }
    public float Trigger { get; set; }
    public float Grip { get; set; }

    public GloveButtons Buttons { get; set; }

    // Every key the source sent (e.g. "A", "(AB)", "Q"), with its raw integer value (1 for valueless flags).
    // Used for non-standard inputs, custom button mapping and the raw data view.
    public Dictionary<string, int> RawValues { get; } = new();

    public long TimestampTicks { get; set; }

    // Built from raw sensor readings by the helper (firmware raw mode) rather than decoded finished values.
    public bool IsRawSensorFrame { get; set; }

    public GloveFrame Clone()
    {
        var copy = new GloveFrame
        {
            HasJointData = HasJointData,
            HasSplay = HasSplay,
            JoystickX = JoystickX,
            JoystickY = JoystickY,
            Trigger = Trigger,
            Grip = Grip,
            Buttons = Buttons,
            TimestampTicks = TimestampTicks,
            IsRawSensorFrame = IsRawSensorFrame,
        };
        Curl.CopyTo(copy.Curl, 0);
        Joints.CopyTo(copy.Joints, 0);
        Splay.CopyTo(copy.Splay, 0);
        foreach (var pair in RawValues) copy.RawValues[pair.Key] = pair.Value;
        return copy;
    }

    public void FillJointsFromCurl()
    {
        for (int finger = 0; finger < FingerCount; finger++)
            for (int joint = 0; joint < JointCount; joint++)
                Joints[finger * JointCount + joint] = Curl[finger];
    }

    public unsafe HandFramePayload ToPayload()
    {
        var payload = new HandFramePayload
        {
            JoystickX = JoystickX,
            JoystickY = JoystickY,
            TriggerValue = Trigger,
            GripValue = Grip,
            Buttons = (uint)Buttons,
        };
        for (int i = 0; i < FingerCount * JointCount; i++) payload.Flexion[i] = Joints[i];
        for (int i = 0; i < FingerCount; i++) payload.Splay[i] = Splay[i];
        return payload;
    }
}
