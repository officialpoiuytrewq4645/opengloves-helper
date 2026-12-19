using System.Runtime.InteropServices;
using OpenGlovesHelper.Core.Compat;
using OpenGlovesHelper.Core.Connections;
using OpenGlovesHelper.Core.Encoding;
using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Processing;
using OpenGlovesHelper.Core.Protocol;
using OpenGlovesHelper.Core.Settings;

namespace OpenGlovesHelper.Tests;

public class EncodingTests
{
    [Fact]
    public void DecodesKatzmodSplayPacket()
    {
        // exact format of the active firmware's Encoding.ino (USING_SPLAY)
        const string line = "A0B4095C2048D1024E3071F2048G0P2047HIJ(AB)0(BB)4095(CB)2048(DB)2048(EB)2048";

        Assert.True(AlphaEncoding.TryDecode(line, 4095, out var frame));
        Assert.Equal(0f, frame.Curl[0], 3);
        Assert.Equal(1f, frame.Curl[1], 3);
        Assert.Equal(0.5f, frame.Curl[2], 2);
        Assert.Equal(-1f, frame.Splay[0], 3);
        Assert.Equal(1f, frame.Splay[1], 3);
        Assert.True(frame.HasSplay);
        Assert.Equal(-1f, frame.JoystickY, 3);
        Assert.Equal(0.5f, frame.Trigger, 2);
        Assert.Equal(GloveButtons.JoystickClick | GloveButtons.TriggerClick | GloveButtons.AClick, frame.Buttons);
        Assert.Equal(1f, frame.Joints[1 * 4 + 2], 3); // joints filled from whole-finger curl
    }

    [Fact]
    public void DecodesCommaSeparatedNoSplayPacket()
    {
        // firmware format without splay uses commas between fingers
        Assert.True(AlphaEncoding.TryDecode("A100,B200,C300,D400,E500,F2048,G2048P0L", 1000, out var frame));
        Assert.Equal(0.5f, frame.Curl[4], 3);
        Assert.False(frame.HasSplay);
        Assert.True(frame.Buttons.HasFlag(GloveButtons.Grab));
    }

    [Fact]
    public void DecodesPerJointValues()
    {
        Assert.True(AlphaEncoding.TryDecode("B1000(BAA)0(BAB)500(BAC)1000", 1000, out var frame));
        Assert.True(frame.HasJointData);
        Assert.Equal(0f, frame.Joints[4], 3);
        Assert.Equal(0.5f, frame.Joints[5], 3);
        Assert.Equal(1f, frame.Joints[6], 3);
        Assert.Equal(1f, frame.Joints[7], 3); // not sent: falls back to whole curl
    }

    [Fact]
    public void KeepsUnknownKeysForCustomMapping()
    {
        Assert.True(AlphaEncoding.TryDecode("A10Q(XA)77", 4095, out var frame));
        Assert.Equal(1, frame.RawValues["Q"]);
        Assert.Equal(77, frame.RawValues["(XA)"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage!!")]
    [InlineData("Z(ZV)3(ZH)1")]
    public void RejectsEmptyAndInfoPackets(string line)
    {
        Assert.False(AlphaEncoding.TryDecode(line, 4095, out _));
    }

    [Fact]
    public void EncodeDecodeRoundTrip()
    {
        var original = SimulatedGloveConnection.BuildFrame(3.7);
        var line = AlphaEncoding.Encode(original, 4095);
        Assert.True(AlphaEncoding.TryDecode(line, 4095, out var decoded));
        for (int finger = 0; finger < 5; finger++)
        {
            Assert.Equal(original.Curl[finger], decoded.Curl[finger], 2);
            Assert.Equal(original.Splay[finger], decoded.Splay[finger], 2);
        }

        Assert.Equal(original.Buttons, decoded.Buttons);
    }

    [Fact]
    public void ForceFeedbackEncodingMatchesFirmwareDecoder()
    {
        Assert.Equal("A0B250C500D750E1000\n", AlphaEncoding.EncodeForceFeedback(new short[] { 0, 250, 500, 750, 1000 }));
    }

    [Fact]
    public void LineAssemblerHandlesSplitAndJoinedChunks()
    {
        var lines = new List<string>();
        var assembler = new LineAssembler();
        assembler.Append("A1B2\nA3", lines.Add);
        assembler.Append("B4\r\n\nA5\n", lines.Add);
        Assert.Equal(new[] { "A1B2", "A3B4", "A5" }, lines);
    }
}

public class ProtocolTests
{
    // must match the static_asserts in driver/src/services/helper_link_protocol.h
    [Fact]
    public void StructSizesMatchDriver()
    {
        Assert.Equal(8, Marshal.SizeOf<MessageHeader>());
        Assert.Equal(36, Marshal.SizeOf<HelloPayload>());
        Assert.Equal(37, Marshal.SizeOf<HelloAckPayload>());
        Assert.Equal(120, Marshal.SizeOf<HandFramePayload>());
        Assert.Equal(65, Marshal.SizeOf<DriverStatusPayload>());
        Assert.Equal(10, Marshal.SizeOf<ForceFeedbackPayload>());
        Assert.Equal(12, Marshal.SizeOf<HapticPayload>());
    }

    [Fact]
    public void LegacyPipeStructSizesMatchOriginalDriver()
    {
        Assert.Equal(LegacyInputPipeConnection.V1Size, Marshal.SizeOf<LegacyInputV1>());
        Assert.Equal(LegacyInputPipeConnection.V2Size, Marshal.SizeOf<LegacyInputV2>());
    }

    [Fact]
    public unsafe void MessageRoundTrip()
    {
        var frame = new GloveFrame { Trigger = 0.25f, Buttons = GloveButtons.AClick | GloveButtons.Menu };
        frame.Curl[3] = 0.75f;
        frame.FillJointsFromCurl();

        var message = StructSerializer.BuildMessage(MessageType.HandFrame, frame.ToPayload());
        Assert.True(StructSerializer.TryReadHeader(message, out var header));
        Assert.Equal((ushort)MessageType.HandFrame, header.Type);
        Assert.True(StructSerializer.TryReadPayload(message, out HandFramePayload payload));
        Assert.Equal(0.75f, payload.Flexion[3 * 4 + 1]);
        Assert.Equal(0.25f, payload.TriggerValue);
        Assert.Equal((uint)(GloveButtons.AClick | GloveButtons.Menu), payload.Buttons);
    }

    [Fact]
    public unsafe void DecodesLegacyV2Struct()
    {
        var data = new LegacyInputV2();
        data.Base.Flexion[4] = 1f; // index joint 0
        data.Base.Splay[0] = -2f; // "no splay"
        data.Base.AButton = true;
        data.TriggerValue = 0.4f;

        var bytes = new byte[Marshal.SizeOf<LegacyInputV2>()];
        MemoryMarshal.Write(bytes, in data);

        var frame = LegacyInputPipeConnection.Decode(bytes, 2);
        Assert.Equal(0.25f, frame.Curl[1], 3);
        Assert.Equal(0f, frame.Splay[0]);
        Assert.True(frame.Buttons.HasFlag(GloveButtons.AClick));
        Assert.Equal(0.4f, frame.Trigger, 3);
    }
}

public class ProcessingTests
{
    private static GloveFrame Frame(float curl)
    {
        var frame = new GloveFrame { TimestampTicks = DateTime.UtcNow.Ticks };
        for (int i = 0; i < 5; i++) frame.Curl[i] = curl;
        frame.FillJointsFromCurl();
        return frame;
    }

    [Fact]
    public void CalibrationRangeAndInvert()
    {
        var settings = new HandSettings();
        settings.Curl[0].Min = 0.2f;
        settings.Curl[0].Max = 0.6f;
        settings.Curl[1].Invert = true;

        var output = new SignalProcessor().Process(Frame(0.4f), settings);
        Assert.Equal(0.5f, output.Curl[0], 3);
        Assert.Equal(0.6f, output.Curl[1], 3);
        Assert.Equal(0.5f, output.Joints[2], 3);
    }

    [Fact]
    public void MedianFilterRemovesSpike()
    {
        var settings = new HandSettings();
        settings.Curl[0].Filter = FilterType.Median;
        settings.Curl[0].MedianWindow = 3;

        var processor = new SignalProcessor();
        processor.Process(Frame(0.1f), settings);
        processor.Process(Frame(0.1f), settings);
        var spiked = processor.Process(Frame(1f), settings);
        Assert.Equal(0.1f, spiked.Curl[0], 3);
    }

    [Fact]
    public void SmoothingConvergesToInput()
    {
        var settings = new HandSettings();
        settings.Curl[0].Filter = FilterType.Smoothing;
        settings.Curl[0].SmoothingStrength = 0.8f;

        var processor = new SignalProcessor();
        processor.Process(Frame(0f), settings);
        var first = processor.Process(Frame(1f), settings);
        Assert.InRange(first.Curl[0], 0.15f, 0.25f);

        GloveFrame last = first;
        for (int i = 0; i < 100; i++) last = processor.Process(Frame(1f), settings);
        Assert.Equal(1f, last.Curl[0], 2);
    }

    [Fact]
    public void DerivedGrabAndCustomMapping()
    {
        var settings = new HandSettings { DeriveGrab = true, GrabThreshold = 0.7f };
        settings.ButtonMappings.Add(new ButtonMapping { SourceKey = "Q", Target = GloveButtons.BClick });
        settings.ButtonMappings.Add(new ButtonMapping { SourceKey = "(XA)", Target = GloveButtons.Menu, Threshold = 2000 });

        var frame = Frame(0.9f);
        frame.RawValues["Q"] = 1;
        frame.RawValues["(XA)"] = 1500;

        var output = new SignalProcessor().Process(frame, settings);
        Assert.True(output.Buttons.HasFlag(GloveButtons.Grab));
        Assert.True(output.Buttons.HasFlag(GloveButtons.BClick));
        Assert.False(output.Buttons.HasFlag(GloveButtons.Menu));
        Assert.Equal(1f, output.Grip);
    }

    [Fact]
    public void FirmwareButtonsCanBeIgnored()
    {
        var settings = new HandSettings { UseFirmwareButtons = false };
        var frame = Frame(0f);
        frame.Buttons = GloveButtons.AClick;
        Assert.Equal(GloveButtons.None, new SignalProcessor().Process(frame, settings).Buttons);
    }

    [Fact]
    public void SettingsSerialiseRoundTrip()
    {
        var settings = new AppSettings();
        settings.Left.Connection = ConnectionType.BluetoothLe;
        settings.Right.Curl[2].Filter = FilterType.OneEuro;
        settings.Right.ButtonMappings.Add(new ButtonMapping { SourceKey = "Q", Target = GloveButtons.Menu });

        var path = Path.Combine(Path.GetTempPath(), $"ogh-test-{Guid.NewGuid()}.json");
        try
        {
            SettingsStore.Save(settings, path);
            var loaded = SettingsStore.Load(path);
            Assert.Equal(ConnectionType.BluetoothLe, loaded.Left.Connection);
            Assert.Equal(FilterType.OneEuro, loaded.Right.Curl[2].Filter);
            Assert.Equal(GloveButtons.Menu, loaded.Right.ButtonMappings[0].Target);
            Assert.Contains("\"BluetoothLe\"", File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
