using System.Diagnostics;
using System.Globalization;
using OpenGlovesHelper.Core;
using OpenGlovesHelper.Core.Connections;
using OpenGlovesHelper.Core.Protocol;
using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Session;
using OpenGlovesHelper.Core.Settings;
using Xunit;
using Xunit.Abstractions;

namespace OpenGlovesHelper.Tests;

/// <summary>
/// The whole calibration flow against a scripted glove that runs the firmware's own maths (4.2-katzmod input.ino:
/// turn unwrap, ZCircle, hostCurlPosition): fit circles, capture range, zero, Set open/closed (some fingers set the
/// "wrong" way round, one inverted), check raw mode, apply to the glove, check glove mode, then edit live.
/// </summary>
public class CalibrationPipelineTests(ITestOutputHelper output)
{
    // thumb .. pinky: how far each magnet turns over the full finger stroke, where it starts, which way it spins
    private static readonly double[] TurnsPerStroke = [0.95, 0.75, 0.8, 0.7, 0.65];
    private static readonly double[] StartAngle = [-2.6, 2.6, 0.3, -1.0, 1.8];
    private static readonly int[] Direction = [1, -1, 1, -1, 1];

    // set open at 10% / closed at 90% of the stroke - except these, set the other way round
    private static readonly bool[] SetReversed = [true, false, false, true, false];
    private static readonly bool[] Inverted = [false, false, false, false, true];
    private const double OpenPose = 0.1, ClosedPose = 0.9;

    private static double Expected(int finger, double pose)
    {
        double value = Math.Clamp((pose - OpenPose) / (ClosedPose - OpenPose), 0, 1);
        return SetReversed[finger] ^ Inverted[finger] ? 1 - value : value;
    }

    [Fact]
    public void FullCalibrationWithReversedFingersWorksInRawAndGloveMode()
    {
        var glove = new FirmwareReplicaGlove(TurnsPerStroke, StartAngle, Direction);
        var settings = new HandSettings { Connection = ConnectionType.Simulated, SplayEnabled = false };
        settings.Raw.Enabled = true;
        using var session = new HandSession(HandSide.Left, settings, "test") { ConnectionFactory = _ => glove };
        session.Start(legacyPipesEnabled: false);
        Assert.True(WaitFor(() => session.RawModeActive, 5000), "raw mode never started");

        // 1  sensor circles
        for (int cycle = 0; cycle < 3; cycle++) { MoveAll(glove, 1, 1.0); MoveAll(glove, 0, 1.0); }
        session.Mixer.FitSensorRanges(settings.Raw);
        session.SendSensorCircles();
        session.Mixer.ResetRotation();
        Assert.True(WaitFor(() => glove.CirclesReceived == 5, 2000), "glove didn't get the circles");

        // 2  capture range
        session.StartAutoRange();
        for (int cycle = 0; cycle < 2; cycle++) { MoveAll(glove, 1, 1.0); MoveAll(glove, 0, 1.0); }
        Assert.True(session.FinishAutoRange());
        output.WriteLine("modes: " + string.Join(", ", Enumerable.Range(0, 5).Select(f => settings.Raw.WrapAngle[f] == null ? "turns" : "gap")));
        Assert.Null(settings.Raw.WrapAngle[0]); // thumb: nearly a full turn -> counts turns
        Assert.All(Enumerable.Range(1, 4), f => Assert.NotNull(settings.Raw.WrapAngle[f]));

        // 3  zero with the hand open
        Hold(glove, Pose(_ => 0), 300);
        session.Mixer.ResetRotation();
        Hold(glove, Pose(_ => 0), 200);

        // optional: Set open / Set closed, some fingers the other way round
        Hold(glove, Pose(f => SetReversed[f] ? ClosedPose : OpenPose), 500);
        Assert.True(session.SetCurlEndpoint(open: true));
        Hold(glove, Pose(f => SetReversed[f] ? OpenPose : ClosedPose), 500);
        Assert.True(session.SetCurlEndpoint(open: false));
        settings.Curl[4].Invert = Inverted[4];
        for (int f = 0; f < 5; f++) output.WriteLine($"{GloveFrame.FingerNames[f]}: min {settings.Curl[f].Min:F3} max {settings.Curl[f].Max:F3} full {session.FullRange(f)}");

        CheckOutputs(session, glove, "raw mode");

        // 4  put it on the glove (hand at the pose each finger calls open: the glove zeroes turns there)
        Hold(glove, Pose(f => SetReversed[f] ^ Inverted[f] ? ClosedPose : OpenPose), 300);
        Assert.True(session.ApplyCalibrationToGloveAsync().GetAwaiter().GetResult());
        Assert.True(WaitFor(() => !session.RawModeActive && session.History.Latest?.Raw.IsRawSensorFrame == false, 6000), "glove didn't leave raw mode");
        output.WriteLine("sent to glove: " + string.Join(" | ", glove.CalibrationCommands));
        CheckOutputs(session, glove, "glove mode");

        // live edits in glove mode: invert flips, removing the set points goes back to the captured range
        settings.Curl[1].Invert = true;
        Hold(glove, Pose(_ => 0.3), 500);
        Assert.InRange(Output(session, 1), 0.72, 0.78);
        settings.Curl[1].Invert = false;

        session.ClearCurlEndpoints();
        foreach (double pose in new[] { 0.3, 0.5, 0.7 })
        {
            Hold(glove, Pose(_ => pose), 500);
            // full range is the whole stroke; the glove only sends the part between the applied ends, which covers these
            Assert.InRange(Output(session, 1), pose - 0.04, pose + 0.04);
            Assert.InRange(Output(session, 2), pose - 0.04, pose + 0.04);
        }
    }

    private void CheckOutputs(HandSession session, FirmwareReplicaGlove glove, string stage)
    {
        foreach (double pose in new[] { 0.0, 0.1, 0.3, 0.5, 0.7, 0.9, 1.0, 0.5, 0.05 })
        {
            Hold(glove, Pose(_ => pose), 450);
            var line = string.Join(" ", Enumerable.Range(0, 5).Select(f => $"{Output(session, f):F3}/{Expected(f, pose):F3}"));
            output.WriteLine($"{stage} pose {pose:F2}: {line}");
            for (int f = 0; f < 5; f++)
                Assert.True(Math.Abs(Output(session, f) - Expected(f, pose)) < 0.04,
                    $"{stage}: {GloveFrame.FingerNames[f]} at pose {pose}: got {Output(session, f):F3}, expected {Expected(f, pose):F3}");
        }
    }

    private static double Output(HandSession session, int finger) => session.History.Latest!.Value.Processed.Curl[finger];

    private static double[] Pose(Func<int, double> perFinger) => Enumerable.Range(0, 5).Select(perFinger).ToArray();

    private static void MoveAll(FirmwareReplicaGlove glove, double target, double seconds) => Move(glove, Pose(_ => target), seconds);

    private static void Move(FirmwareReplicaGlove glove, double[] target, double seconds)
    {
        var start = glove.Pose;
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed.TotalSeconds < seconds)
        {
            double fraction = stopwatch.Elapsed.TotalSeconds / seconds;
            glove.Pose = Enumerable.Range(0, 5).Select(f => start[f] + (target[f] - start[f]) * fraction).ToArray();
            Thread.Sleep(5);
        }

        glove.Pose = target;
    }

    // move there at a finger-like speed, then stay still
    private static void Hold(FirmwareReplicaGlove glove, double[] pose, int milliseconds)
    {
        double distance = Enumerable.Range(0, 5).Max(f => Math.Abs(pose[f] - glove.Pose[f]));
        if (distance > 0) Move(glove, pose, Math.Max(0.1, distance * 0.8));
        Thread.Sleep(milliseconds);
    }

    private static bool WaitFor(Func<bool> condition, int timeoutMs)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            Thread.Sleep(20);
        }

        return condition();
    }
}

/// <summary>
/// A glove whose sensors follow a pose (0 = open .. 1 = closed per finger) and whose firmware side copies
/// 4.2-katzmod: sin/cos scaling with map(), the half-turn unwrap, raw packets with (xU) centi-turns, ZCircle,
/// ZCurl and hostCurlPosition. The firmware loop runs 10x per packet, packets at ~200/s.
/// </summary>
public sealed class FirmwareReplicaGlove : GloveConnectionBase
{
    private const int AnalogMax = 4095;
    private const int SubSteps = 10;
    private readonly double[] _turnsPerStroke, _startAngle;
    private readonly int[] _direction;
    private readonly object _lock = new();
    private readonly Queue<string> _replies = new();
    private readonly Random _noise = new(7);
    private Thread? _thread;
    private volatile bool _running;
    private double[] _pose = new double[5];
    private double[] _lastLoopPose = new double[5];

    // sensors: each one a bit off-centre and a different size, like the real ones
    private readonly double[] _sinCenter = [2600, 2650, 2550, 2700, 2620], _sinAmplitude = [500, 470, 520, 450, 490];
    private readonly double[] _cosCenter = [2650, 2580, 2700, 2600, 2560], _cosAmplitude = [420, 440, 400, 460, 430];

    // firmware state
    private readonly int[] _sinMin = new int[5], _sinMax = new int[5], _cosMin = new int[5], _cosMax = new int[5];
    private readonly double[] _previousAngle = new double[5];
    private readonly bool[] _previousAngleValid = new bool[5];
    private readonly int[] _totalOffset = new int[5];
    private readonly double[] _lastTotalAngle = new double[5], _lastCircleRadius = new double[5];
    private readonly int[] _sinRaw = new int[5], _cosRaw = new int[5];
    private bool _rawMode;
    private readonly int[] _curlMode = new int[5];
    private readonly float[] _wrapAngle = new float[5], _curlOpen = new float[5], _curlClosed = new float[5];
    private readonly int[] _hostZeroTurns = new int[5];
    private readonly bool[] _hostZeroPending = [true, true, true, true, true];
    private readonly double[] _lastHostTurns = new double[5];
    private readonly bool[] _lastHostTurnsValid = new bool[5];
    private readonly int[] _position = new int[5];

    public FirmwareReplicaGlove(double[] turnsPerStroke, double[] startAngle, int[] direction)
    {
        (_turnsPerStroke, _startAngle, _direction) = (turnsPerStroke, startAngle, direction);
        for (int finger = 0; finger < 5; finger++)
        {
            // a sensor range saved on the glove from long ago: roughly right
            (_sinMin[finger], _sinMax[finger]) = ((int)(_sinCenter[finger] - _sinAmplitude[finger] * 1.05), (int)(_sinCenter[finger] + _sinAmplitude[finger] * 1.05));
            (_cosMin[finger], _cosMax[finger]) = ((int)(_cosCenter[finger] - _cosAmplitude[finger] * 1.05), (int)(_cosCenter[finger] + _cosAmplitude[finger] * 1.05));
        }
    }

    public override ConnectionType Type => ConnectionType.Simulated;
    public override string Description => "Firmware replica glove";

    public double[] Pose
    {
        get { lock (_lock) return (double[])_pose.Clone(); }
        set { lock (_lock) _pose = (double[])value.Clone(); }
    }

    public int CirclesReceived { get; private set; }
    public List<string> CalibrationCommands { get; } = [];

    public override void Start()
    {
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "Firmware replica glove" };
        _thread.Start();
    }

    public override void Stop()
    {
        _running = false;
        _thread?.Join(1000);
        SetState(ConnectionState.Stopped);
    }

    public override bool Write(string data)
    {
        lock (_lock)
        {
            foreach (var line in data.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!line.StartsWith('Z')) continue;
                var parts = line[1..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;
                int Argument(int index) => int.Parse(parts[index], CultureInfo.InvariantCulture);
                switch (parts[0].ToLowerInvariant())
                {
                    case "info":
                        _replies.Enqueue($"Z:info fw=replica raw={(_rawMode ? 1 : 0)} analogmax={AnalogMax}");
                        break;
                    case "raw":
                        _rawMode = parts.Length > 1 && parts[1] == "1";
                        _replies.Enqueue(_rawMode ? "Z:raw 1" : "Z:raw 0");
                        break;
                    case "circle":
                        int circleFinger = Argument(1);
                        (_sinMin[circleFinger], _sinMax[circleFinger], _cosMin[circleFinger], _cosMax[circleFinger]) = (Argument(2), Argument(3), Argument(4), Argument(5));
                        CirclesReceived++;
                        _replies.Enqueue($"Z:ok circle {circleFinger}");
                        break;
                    case "curl":
                        int finger = Argument(1);
                        _curlMode[finger] = Argument(2);
                        _wrapAngle[finger] = Argument(3) / 1000.0f;
                        _curlOpen[finger] = Argument(4) / 1000.0f;
                        _curlClosed[finger] = Argument(5) / 1000.0f;
                        _hostZeroPending[finger] = true;
                        _lastHostTurnsValid[finger] = false;
                        CalibrationCommands.Add(line);
                        _replies.Enqueue($"Z:ok curl {finger}");
                        break;
                    case "zero":
                        if (parts.Length >= 3)
                        {
                            int zeroFinger = Argument(1);
                            _hostZeroTurns[zeroFinger] = Argument(2);
                            _hostZeroPending[zeroFinger] = false;
                            _lastHostTurnsValid[zeroFinger] = false;
                            _replies.Enqueue($"Z:ok zero {zeroFinger}");
                        }
                        else
                        {
                            for (int i = 0; i < 5; i++) _hostZeroPending[i] = true;
                            _replies.Enqueue("Z:ok zero");
                        }
                        break;
                    case "clearcal":
                        Array.Clear(_curlMode);
                        _replies.Enqueue("Z:ok clearcal");
                        break;
                    case "splay":
                    case "savecal":
                        _replies.Enqueue($"Z:ok {parts[0].ToLowerInvariant()}");
                        break;
                    default:
                        _replies.Enqueue($"Z:error unknown command {parts[0]}");
                        break;
                }
            }
        }

        return _running;
    }

    private static int Map(long value, long inMin, long inMax, long outMin, long outMax) =>
        (int)((value - inMin) * (outMax - outMin) / (inMax - inMin) + outMin);

    private void FirmwareLoop(double[] pose)
    {
        for (int i = 0; i < 5; i++)
        {
            double magnet = _startAngle[i] + _direction[i] * pose[i] * _turnsPerStroke[i] * 2 * Math.PI;
            _sinRaw[i] = (int)Math.Round(_sinCenter[i] + _sinAmplitude[i] * Math.Sin(magnet) + _noise.Next(-3, 4));
            _cosRaw[i] = (int)Math.Round(_cosCenter[i] + _cosAmplitude[i] * Math.Cos(magnet) + _noise.Next(-3, 4));

            int sinScaled = Map(_sinRaw[i], _sinMin[i], _sinMax[i], -AnalogMax, AnalogMax);
            int cosScaled = Map(_cosRaw[i], _cosMin[i], _cosMax[i], -AnalogMax, AnalogMax);
            double angleRaw = Math.Atan2(sinScaled, cosScaled);
            double radius = Math.Sqrt((double)sinScaled * sinScaled + (double)cosScaled * cosScaled) / AnalogMax;
            bool offCircle = radius < 0.7 || radius > 1.3;
            if (offCircle && _previousAngleValid[i]) angleRaw = _previousAngle[i];
            else if (_previousAngleValid[i])
            {
                double delta = angleRaw - _previousAngle[i];
                if (delta > Math.PI) _totalOffset[i]--;
                else if (delta < -Math.PI) _totalOffset[i]++;
            }

            _previousAngle[i] = angleRaw;
            _previousAngleValid[i] = true;
            _lastTotalAngle[i] = angleRaw + 2 * Math.PI * _totalOffset[i];
            _lastCircleRadius[i] = radius;
            _position[i] = HostCurlPosition(i);
        }
    }

    // input.ino hostCurlPosition (MIXING_SINCOS)
    private int HostCurlPosition(int i)
    {
        int mode = _curlMode[i];
        if (mode == 0) return -1;
        float span = _curlClosed[i] - _curlOpen[i];
        if (Math.Abs(span) < 0.0001f) return -1;

        double turns;
        if (_lastCircleRadius[i] < 0.7f || _lastCircleRadius[i] > 1.3f)
        {
            if (!_lastHostTurnsValid[i]) return -1;
            turns = _lastHostTurns[i];
        }
        else if (mode == 1)
        {
            double fromGap = (_lastTotalAngle[i] - _wrapAngle[i]) % (2 * Math.PI); // same sign rules as C fmod
            if (fromGap < 0) fromGap += 2 * Math.PI;
            turns = fromGap / (2 * Math.PI);
            if (_lastHostTurnsValid[i] && Math.Abs(turns - _lastHostTurns[i]) > 0.5) turns = _lastHostTurns[i];
        }
        else
        {
            double total = _lastTotalAngle[i] / (2 * Math.PI);
            if (_hostZeroPending[i])
            {
                _hostZeroTurns[i] = (int)Math.Round(total - _curlOpen[i], MidpointRounding.AwayFromZero);
                _hostZeroPending[i] = false;
            }

            turns = total - _hostZeroTurns[i];
        }

        _lastHostTurns[i] = turns;
        _lastHostTurnsValid[i] = true;
        long position = (long)((turns - _curlOpen[i]) / span * AnalogMax);
        return (int)Math.Clamp(position, 0, AnalogMax);
    }

    private void Run()
    {
        SetState(ConnectionState.Connected);
        while (_running)
        {
            string line;
            var replies = new List<string>();
            lock (_lock)
            {
                for (int step = 1; step <= SubSteps; step++)
                    FirmwareLoop(Enumerable.Range(0, 5).Select(f => _lastLoopPose[f] + (_pose[f] - _lastLoopPose[f]) * step / SubSteps).ToArray());
                _lastLoopPose = (double[])_pose.Clone();

                if (_rawMode)
                {
                    var builder = new System.Text.StringBuilder();
                    for (int i = 0; i < 5; i++)
                    {
                        char letter = "ABCDE"[i];
                        int centiTurns = (int)(_lastTotalAngle[i] / (2 * Math.PI) * 100);
                        builder.Append(CultureInfo.InvariantCulture, $"({letter}S){_sinRaw[i]}({letter}C){_cosRaw[i]}({letter}P){AnalogMax / 2}({letter}U){centiTurns}");
                    }

                    line = builder.Append("F2047G2047").ToString();
                }
                else
                {
                    line = string.Concat(Enumerable.Range(0, 5).Select(i => $"{"ABCDE"[i]}{Math.Max(0, _position[i])}")) + "F2047G2047";
                }

                while (_replies.Count > 0) replies.Add(_replies.Dequeue());
            }

            RaiseLine(line);
            foreach (var reply in replies) RaiseLine(reply);
            Thread.Sleep(5);
        }
    }
}
