using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using OpenGlovesHelper.Core;
using OpenGlovesHelper.Core.Connections;
using OpenGlovesHelper.Core.Encoding;
using OpenGlovesHelper.Core.Protocol;
using OpenGlovesHelper.Core.Session;
using OpenGlovesHelper.Core.Settings;
using Xunit;
using Xunit.Abstractions;

namespace OpenGlovesHelper.Tests;

/// <summary>
/// Stock LucidGloves firmware (LucidVR/lucidgloves main = P4, proto5 = P5) talking to the helper: no Z command
/// support, alpha or legacy encoding, and - with force feedback on - a blocking read after every packet.
/// </summary>
public class StockFirmwareTests(ITestOutputHelper output)
{
    private static bool WaitFor(Func<bool> condition, int timeoutMilliseconds)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < timeoutMilliseconds)
        {
            if (condition()) return true;
            Thread.Sleep(20);
        }

        return condition();
    }

    private static (HandSession Session, StockLucidGlove Glove) Start(StockLucidGlove glove, Action<HandSettings>? configure = null)
    {
        var settings = new HandSettings { Connection = ConnectionType.Simulated };
        configure?.Invoke(settings);
        var session = new HandSession(HandSide.Left, settings, "test") { ConnectionFactory = _ => glove };
        session.Start(legacyPipesEnabled: false);
        return (session, glove);
    }

    [Theory]
    [InlineData(StockEncoding.AlphaP4)]
    [InlineData(StockEncoding.AlphaP5)]
    [InlineData(StockEncoding.Legacy)]
    public void StockGloveStreamsAndIsRecognisedAsStock(StockEncoding encoding)
    {
        var (session, glove) = Start(new StockLucidGlove(encoding, forceFeedback: true));
        using (session)
        {
            glove.Fingers = [1000, 2000, 3000, 4095, 0];
            glove.ButtonA = true;

            Assert.True(WaitFor(() => session.GloveLive, 3000), "glove never went live");
            Assert.True(WaitFor(() => session.Firmware == GloveFirmware.Standard, 8000), "not recognised as stock firmware");
            Assert.False(session.SupportsHelperCommands);

            var latest = session.History.Latest;
            Assert.NotNull(latest);
            var raw = latest!.Value.Raw;
            Assert.Equal(1000 / 4095f, raw.Curl[0], 3);
            Assert.Equal(1f, raw.Curl[3], 3);
            Assert.True(raw.Buttons.HasFlag(GloveButtons.AClick));
            if (encoding == StockEncoding.AlphaP5)
            {
                Assert.True(raw.HasSplay);
                Assert.Equal((2048 / 4095f - 0.5f) * 2f, raw.Splay[1], 2);
            }

            // the keep-alive newline answers the firmware's blocking read, so it isn't stuck at ~1 packet a second
            int before = glove.PacketsSent;
            Thread.Sleep(1000);
            int perSecond = glove.PacketsSent - before;
            output.WriteLine($"{encoding}: {perSecond} packets/s, commands seen by the glove: {string.Join(", ", glove.CommandLinesReceived)}");
            Assert.True(perSecond > 20, $"only {perSecond} packets/s");

            // only the identification probe ever reaches a stock glove
            Assert.All(glove.CommandLinesReceived, line => Assert.Equal("ZInfo", line));
        }
    }

    [Fact]
    public void RawModeOnAStockGloveExplainsInsteadOfSendingCommands()
    {
        var (session, glove) = Start(new StockLucidGlove(StockEncoding.AlphaP5, forceFeedback: true), settings => settings.Raw.Enabled = true);
        using (session)
        {
            Assert.True(WaitFor(() => session.Firmware == GloveFirmware.Standard, 8000));
            Assert.True(WaitFor(() => session.RawModeProblem?.Contains("standard LucidGloves firmware") == true, 3000), session.RawModeProblem);
            Thread.Sleep(2000);
            Assert.DoesNotContain(glove.CommandLinesReceived, line => line.StartsWith("ZRaw"));
            Assert.False(session.RawModeActive);
        }
    }

    [Theory]
    [InlineData(StockEncoding.AlphaP4)]
    [InlineData(StockEncoding.Legacy)]
    public void ForceFeedbackReachesStockServos(StockEncoding encoding)
    {
        var (session, glove) = Start(new StockLucidGlove(encoding, forceFeedback: true), settings => settings.ForceFeedbackEnabled = true);
        using (session)
        {
            Assert.True(WaitFor(() => session.GloveLive, 3000));
            Thread.Sleep(200); // a packet or two, so the helper knows which encoding the glove speaks
            session.SendForceFeedback([0, 250, 500, 750, 1000], "test");
            Assert.True(WaitFor(() => glove.ServoValues.SequenceEqual([0, 250, 500, 750, 1000]), 2000),
                $"servos at {string.Join(",", glove.ServoValues)}");
        }
    }

    [Fact]
    public void ArduinoNanoRangeIsDetected()
    {
        // Prototype 3.1 on an Arduino Nano: old legacy encoding, no force feedback, values 0..1023
        var (session, glove) = Start(new StockLucidGlove(StockEncoding.Legacy, forceFeedback: false, analogMax: 1023));
        using (session)
        {
            glove.Fingers = [1023, 512, 0, 0, 0];
            Assert.True(WaitFor(() => session.Settings.MaxAnalogValue == 1023, 15000), "Nano range never detected");
            Assert.True(WaitFor(() => session.History.Latest?.Raw.Curl[0] > 0.99f, 2000), "full curl doesn't read as full");
            Assert.True(WaitFor(() => MathF.Abs(session.History.Latest!.Value.Raw.JoystickX) < 0.01f, 2000), "joystick not centred");
        }
    }

    [Fact]
    public void Esp32RangeIsRestoredAfterANanoSetting()
    {
        var (session, glove) = Start(new StockLucidGlove(StockEncoding.AlphaP4, forceFeedback: true), settings => settings.MaxAnalogValue = 1023);
        using (session)
        {
            Assert.True(WaitFor(() => session.Settings.MaxAnalogValue == 4095, 10000), "ESP32 range never restored");
        }
    }

    [Fact]
    public void CustomRangeIsLeftAlone()
    {
        var (session, glove) = Start(new StockLucidGlove(StockEncoding.Legacy, forceFeedback: false, analogMax: 1023), settings => settings.MaxAnalogValue = 2000);
        using (session)
        {
            Assert.True(WaitFor(() => session.Firmware == GloveFirmware.Standard, 8000));
            Thread.Sleep(4000);
            Assert.Equal(2000, session.Settings.MaxAnalogValue);
        }
    }

    [Fact]
    public void LegacyLineDecodes()
    {
        Assert.True(AlphaEncoding.TryDecode("4095&2047&0&100&200&4095&0&1&0&1&0&0&1\n", 4095, out var frame));
        Assert.Equal(1f, frame.Curl[0], 3);
        Assert.Equal(0f, frame.Curl[2], 3);
        Assert.Equal(1f, frame.JoystickX, 3);
        Assert.Equal(-1f, frame.JoystickY, 3);
        Assert.True(frame.Buttons.HasFlag(GloveButtons.JoystickClick));
        Assert.True(frame.Buttons.HasFlag(GloveButtons.AClick));
        Assert.True(frame.Buttons.HasFlag(GloveButtons.Pinch));
        Assert.False(frame.Buttons.HasFlag(GloveButtons.TriggerClick));
        Assert.False(AlphaEncoding.TryDecode("12&x&3", 4095, out _));
    }
}

public enum StockEncoding
{
    AlphaP4, // fingers, joystick, trigger, buttons
    AlphaP5, // + splay (AB)..(EB)
    Legacy,  // a&b&c...
}

/// <summary>
/// Behaves like LucidVR's stock firmware loop (src/Main.cpp, AlphaEncoding.cpp / LegacyEncoding.cpp): send a packet,
/// then - with USING_FORCE_FEEDBACK - wait up to 1 s for a line (Serial.readBytesUntil). A line of 5+ characters is
/// decoded as servo values (missing fingers = 0) and checked for the three special commands. It never replies.
/// </summary>
public sealed class StockLucidGlove(StockEncoding encoding, bool forceFeedback, int analogMax = 4095) : GloveConnectionBase
{
    // ANALOG_MAX: 4095 on an ESP32, 1023 on an Arduino Nano
    private int AnalogMax => analogMax;
    private static readonly string[] SpecialCommands = ["SaveInter", "SaveTravel", "ClearData"];

    private readonly object _lock = new();
    private readonly Queue<string> _incoming = new();
    private readonly AutoResetEvent _lineArrived = new(false);
    private string _partial = "";
    private Thread? _thread;
    private volatile bool _running;

    public int[] Fingers { get; set; } = [0, 0, 0, 0, 0];
    public bool ButtonA { get; set; }
    public int[] ServoValues { get; private set; } = [0, 0, 0, 0, 0];
    public List<string> CommandLinesReceived { get; } = [];
    public int PacketsSent { get; private set; }

    // a real stock glove is on USB serial (or classic Bluetooth): that's what the keep-alive newline is for
    public override ConnectionType Type => ConnectionType.Serial;
    public override string Description => $"Stock LucidGloves ({encoding})";

    public override void Start()
    {
        _running = true;
        SetState(ConnectionState.Connected);
        _thread = new Thread(Run) { IsBackground = true, Name = "Stock glove" };
        _thread.Start();
    }

    public override void Stop()
    {
        _running = false;
        _lineArrived.Set();
        _thread?.Join(2000);
        SetState(ConnectionState.Stopped);
    }

    public override bool Write(string data)
    {
        lock (_lock)
        {
            _partial += data;
            int newline;
            while ((newline = _partial.IndexOf('\n')) >= 0)
            {
                _incoming.Enqueue(_partial[..newline]);
                _partial = _partial[(newline + 1)..];
            }
        }

        _lineArrived.Set();
        return true;
    }

    private string Encode()
    {
        var fingers = Fingers;
        if (encoding == StockEncoding.Legacy)
            return $"{fingers[0]}&{fingers[1]}&{fingers[2]}&{fingers[3]}&{fingers[4]}&{AnalogMax / 2}&{AnalogMax / 2}&0&0&{(ButtonA ? 1 : 0)}&0&0&0\n";

        string splay = encoding == StockEncoding.AlphaP5 ? "(AB)2048(BB)2048(CB)2048(DB)2048(EB)2048" : "";
        int trigger = fingers[1] > AnalogMax / 2 ? (fingers[1] - AnalogMax / 2) * 2 : 0;
        return $"A{fingers[0]}B{fingers[1]}C{fingers[2]}D{fingers[3]}E{fingers[4]}F{AnalogMax / 2}G{AnalogMax / 2}P{trigger}{(ButtonA ? "J" : "")}{splay}\n";
    }

    private void Run()
    {
        while (_running)
        {
            RaiseLine(Encode().TrimEnd('\n'));
            PacketsSent++;

            if (forceFeedback)
            {
                // readBytesUntil('\n', ..., 100) with the default 1 s timeout
                string? line = null;
                var stopwatch = Stopwatch.StartNew();
                while (_running && line == null && stopwatch.ElapsedMilliseconds < 1000)
                {
                    lock (_lock)
                        if (_incoming.Count > 0) line = _incoming.Dequeue();
                    if (line == null) _lineArrived.WaitOne(20);
                }

                if (line is { Length: >= 5 }) Receive(line);
            }
            else
            {
                Thread.Sleep(10);
            }

            Thread.Sleep(4); // LOOP_TIME
        }
    }

    private void Receive(string line)
    {
        if (line.Contains('Z')) lock (CommandLinesReceived) CommandLinesReceived.Add(line.Trim());

        var servos = new int[5];
        if (encoding == StockEncoding.Legacy)
        {
            // LegacyEncoding::decodeData: strtok on '&', atoi each token ("A250B..." = 0)
            var tokens = line.Split('&', StringSplitOptions.RemoveEmptyEntries);
            for (int finger = 0; finger < 5 && finger < tokens.Length; finger++)
                servos[finger] = int.TryParse(new string(tokens[finger].TakeWhile(char.IsAsciiDigit).ToArray()), out int value) ? value : 0;
            ServoValues = servos;
            return;
        }

        // decodeData: servo values from A..E (missing = 0), then special commands
        for (int finger = 0; finger < 5; finger++)
        {
            int index = line.IndexOf((char)('A' + finger));
            if (index < 0) continue;
            int end = index + 1;
            while (end < line.Length && char.IsAsciiDigit(line[end])) end++;
            servos[finger] = end > index + 1 ? int.Parse(line[(index + 1)..end]) : 0;
        }

        ServoValues = servos;
        _ = SpecialCommands.FirstOrDefault(line.Contains);
    }
}
