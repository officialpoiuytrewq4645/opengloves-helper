using System.Runtime.InteropServices;

namespace OpenGlovesHelper.Core.Protocol;

// Mirror of driver/src/services/helper_link_protocol.h. Keep the two in sync.
public static class HelperLinkProtocol
{
    public const uint ProtocolVersion = 1;
    public const uint MessageMagic = 0x314C474F; // "OGL1"
    public const int MaxMessageSize = 4096;

    // Name as used by NamedPipeClientStream (no \\.\pipe\ prefix)
    public static string PipeName(HandSide hand) => $@"opengloves\link\v1\{hand.ToPipeName()}";
}

public enum MessageType : ushort
{
    Hello = 1,
    HandFrame = 2,
    GloveState = 3,
    Heartbeat = 4,
    ReloadSettings = 5,
    PoseCalibration = 6,
    SetTrackingReference = 7,

    HelloAck = 100,
    DriverStatus = 101,
    ForceFeedback = 102,
    Haptic = 103,
}

[Flags]
public enum GloveButtons : uint
{
    None = 0,
    JoystickClick = 1u << 0,
    TriggerClick = 1u << 1,
    AClick = 1u << 2,
    BClick = 1u << 3,
    Grab = 1u << 4,
    Pinch = 1u << 5,
    Menu = 1u << 6,
    Calibrate = 1u << 7,
    ATouch = 1u << 8,
    BTouch = 1u << 9,
    JoystickTouch = 1u << 10,
    SystemTouch = 1u << 11,
}

public enum PoseCalibrationAction : byte
{
    Start = 1,
    Complete = 2,
    Cancel = 3,
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct MessageHeader
{
    public uint Magic;
    public ushort Type;
    public ushort PayloadSize;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct HelloPayload
{
    public uint ProtocolVersion;
    public fixed byte HelperVersion[32];
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct HelloAckPayload
{
    public uint ProtocolVersion;
    public byte Accepted;
    public fixed byte DriverVersion[32];
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct HandFramePayload
{
    public fixed float Flexion[20]; // [finger * 4 + joint]
    public fixed float Splay[5];
    public float JoystickX;
    public float JoystickY;
    public float TriggerValue;
    public float GripValue;
    public uint Buttons;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct GloveStatePayload
{
    public byte GloveConnected;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct PoseCalibrationPayload
{
    public byte Action;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct SetTrackingReferencePayload
{
    public int DeviceIndex;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct DriverStatusPayload
{
    public byte DeviceAdded;
    public byte DeviceActive;
    public byte HandLive;
    public byte IsCalibrating;
    public int TrackingReferenceIndex;
    public byte PoseValid;
    public fixed float Position[3];
    public fixed float Rotation[4]; // w, x, y, z
    public fixed float OffsetPosition[3];
    public fixed float OffsetRotation[4]; // w, x, y, z
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct ForceFeedbackPayload
{
    public fixed short Values[5];
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct HapticPayload
{
    public float DurationSeconds;
    public float Frequency;
    public float Amplitude;
}

public static class StructSerializer
{
    public static byte[] BuildMessage<T>(MessageType type, in T payload) where T : unmanaged
    {
        int payloadSize = Marshal.SizeOf<T>();
        var message = new byte[Marshal.SizeOf<MessageHeader>() + payloadSize];

        var header = new MessageHeader { Magic = HelperLinkProtocol.MessageMagic, Type = (ushort)type, PayloadSize = (ushort)payloadSize };
        MemoryMarshal.Write(message.AsSpan(), in header);
        MemoryMarshal.Write(message.AsSpan(Marshal.SizeOf<MessageHeader>()), in payload);
        return message;
    }

    public static byte[] BuildEmptyMessage(MessageType type)
    {
        var message = new byte[Marshal.SizeOf<MessageHeader>()];
        var header = new MessageHeader { Magic = HelperLinkProtocol.MessageMagic, Type = (ushort)type, PayloadSize = 0 };
        MemoryMarshal.Write(message.AsSpan(), in header);
        return message;
    }

    public static bool TryReadHeader(ReadOnlySpan<byte> message, out MessageHeader header)
    {
        header = default;
        if (message.Length < Marshal.SizeOf<MessageHeader>()) return false;
        header = MemoryMarshal.Read<MessageHeader>(message);
        return header.Magic == HelperLinkProtocol.MessageMagic && header.PayloadSize == message.Length - Marshal.SizeOf<MessageHeader>();
    }

    public static bool TryReadPayload<T>(ReadOnlySpan<byte> message, out T payload) where T : unmanaged
    {
        payload = default;
        var body = message[Marshal.SizeOf<MessageHeader>()..];
        if (body.Length != Marshal.SizeOf<T>()) return false;
        payload = MemoryMarshal.Read<T>(body);
        return true;
    }

    public static unsafe string ReadFixedString(byte* bytes, int length)
    {
        int end = 0;
        while (end < length && bytes[end] != 0) end++;
        return System.Text.Encoding.ASCII.GetString(bytes, end);
    }

    public static unsafe void WriteFixedString(byte* destination, int length, string value)
    {
        var encoded = System.Text.Encoding.ASCII.GetBytes(value);
        int count = Math.Min(encoded.Length, length - 1);
        for (int i = 0; i < count; i++) destination[i] = encoded[i];
        destination[count] = 0;
    }
}
