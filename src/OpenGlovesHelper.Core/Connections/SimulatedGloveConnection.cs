using OpenGlovesHelper.Core.Encoding;
using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Protocol;

namespace OpenGlovesHelper.Core.Connections;

/// <summary>
/// Fake glove: emits alpha-encoded lines (so the whole decode/processing path is exercised) with fingers
/// opening and closing in a wave, a circling joystick and a slowly cycling button.
/// </summary>
public sealed class SimulatedGloveConnection : GloveConnectionBase
{
    private readonly int _maxAnalogValue;
    private readonly int _rateHz;
    private Thread? _thread;
    private volatile bool _running;

    public SimulatedGloveConnection(int maxAnalogValue = 4095, int rateHz = 100)
    {
        _maxAnalogValue = maxAnalogValue;
        _rateHz = rateHz;
    }

    public override ConnectionType Type => ConnectionType.Simulated;
    public override string Description => $"Simulated glove ({_rateHz} Hz)";

    // Last thing "written" to the glove, for tests and the UI.
    public string? LastWritten { get; private set; }

    public override void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "Simulated glove" };
        _thread.Start();
    }

    public override void Stop()
    {
        _running = false;
        _thread?.Join(1000);
        _thread = null;
        SetState(ConnectionState.Stopped);
    }

    public override bool Write(string data)
    {
        if (data.Trim().Length > 0) LastWritten = data;

        // behave like the OpenGloves Helper firmware's command handler
        foreach (var line in data.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('Z')) continue;
            var parts = line[1..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            string reply = parts[0].ToLowerInvariant() switch
            {
                "info" => $"Z:info fw=simulated name=simulated comm=0 mixing=2 splay=1 mux=1 ffb=0 haptic=0 raw={(RawMode ? 1 : 0)} analogmax={_maxAnalogValue}",
                "raw" => SetRaw(parts.Length > 1 && parts[1] == "1"),
                "ping" => "Z:pong",
                "circle" => RecordCircle(parts),
                "curl" or "splay" or "zero" or "savecal" or "clearcal" => RecordCommand(parts),
                _ => $"Z:error unknown command {parts[0]}",
            };
            _replies.Enqueue(reply);
        }

        return _running;
    }

    public bool RawMode { get; private set; }

    // sensor circles received via ZCircle, by finger
    public System.Collections.Concurrent.ConcurrentDictionary<int, int[]> Circles { get; } = new();

    // other app-calibration commands, in order received
    public System.Collections.Concurrent.ConcurrentQueue<string> CalibrationCommands { get; } = new();

    private string RecordCommand(string[] parts)
    {
        CalibrationCommands.Enqueue(string.Join(' ', parts));
        return $"Z:ok {parts[0].ToLowerInvariant()}";
    }

    private string RecordCircle(string[] parts)
    {
        if (parts.Length != 6 || !int.TryParse(parts[1], out int finger)) return "Z:error circle ?";
        Circles[finger] = parts.Skip(2).Select(int.Parse).ToArray();
        return $"Z:ok circle {finger}";
    }

    // multi-turn pinion: a full finger stroke spins the magnet this many turns
    public const double TurnsPerStroke = 3.0;

    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _replies = new();

    private string SetRaw(bool on)
    {
        RawMode = on;
        return on ? "Z:raw 1" : "Z:raw 0";
    }

    /// <summary>Raw-mode line as the firmware's encodeRaw() would send it for this frame.</summary>
    public static string BuildRawLine(GloveFrame frame, int maxAnalogValue)
    {
        var builder = new System.Text.StringBuilder();
        double center = maxAnalogValue / 2.0;
        double amplitude = maxAnalogValue * 0.35;
        for (int finger = 0; finger < 5; finger++)
        {
            char letter = "ABCDE"[finger];
            double angle = frame.Curl[finger] * TurnsPerStroke * 2 * Math.PI;
            builder.Append('(').Append(letter).Append("S)").Append((int)(center + amplitude * Math.Sin(angle)));
            builder.Append('(').Append(letter).Append("C)").Append((int)(center + amplitude * Math.Cos(angle)));
            builder.Append('(').Append(letter).Append("P)").Append((int)((frame.Splay[finger] / 2 + 0.5) * maxAnalogValue));
        }

        builder.Append('F').Append((int)((frame.JoystickX + 1) / 2 * maxAnalogValue));
        builder.Append('G').Append((int)((frame.JoystickY + 1) / 2 * maxAnalogValue));
        if (frame.Buttons.HasFlag(GloveButtons.AClick)) builder.Append('J');
        if (frame.Buttons.HasFlag(GloveButtons.BClick)) builder.Append('K');
        return builder.ToString();
    }

    private void Run()
    {
        SetState(ConnectionState.Connected);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var interval = TimeSpan.FromSeconds(1.0 / _rateHz);
        var next = stopwatch.Elapsed;

        while (_running)
        {
            double seconds = stopwatch.Elapsed.TotalSeconds;
            var frame = BuildFrame(seconds);
            RaiseLine(RawMode ? BuildRawLine(frame, _maxAnalogValue) : AlphaEncoding.Encode(frame, _maxAnalogValue).TrimEnd('\n'));
            while (_replies.TryDequeue(out var reply)) RaiseLine(reply);

            next += interval;
            var wait = next - stopwatch.Elapsed;
            if (wait > TimeSpan.Zero) Thread.Sleep(wait);
            else next = stopwatch.Elapsed;
        }
    }

    public static GloveFrame BuildFrame(double seconds)
    {
        var frame = new GloveFrame { HasSplay = true };
        for (int finger = 0; finger < 5; finger++)
        {
            frame.Curl[finger] = (float)(0.5 + 0.5 * Math.Sin(seconds * 1.5 - finger * 0.6));
            frame.Splay[finger] = (float)(0.3 * Math.Sin(seconds * 0.7 + finger));
        }

        frame.JoystickX = (float)(0.8 * Math.Cos(seconds));
        frame.JoystickY = (float)(0.8 * Math.Sin(seconds));
        frame.Trigger = frame.Curl[1] > 0.5f ? (frame.Curl[1] - 0.5f) * 2f : 0f;

        int phase = (int)(seconds / 2) % 4;
        if (phase == 1) frame.Buttons |= GloveButtons.AClick;
        if (phase == 3) frame.Buttons |= GloveButtons.BClick;
        if (frame.Curl.Average() > 0.85f) frame.Buttons |= GloveButtons.Grab;

        return frame;
    }
}
