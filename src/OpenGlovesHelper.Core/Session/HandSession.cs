using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenGlovesHelper.Core.Compat;
using OpenGlovesHelper.Core.Connections;
using OpenGlovesHelper.Core.Diagnostics;
using OpenGlovesHelper.Core.Driver;
using OpenGlovesHelper.Core.Encoding;
using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Processing;
using OpenGlovesHelper.Core.Protocol;
using OpenGlovesHelper.Core.Settings;

namespace OpenGlovesHelper.Core.Session;

/// <summary>
/// Which firmware the glove runs. Stock LucidGloves firmware (P4/P5 from LucidVR) never answers the helper's ZInfo
/// probe; the OpenGloves Helper firmware does, and only it understands the other Z commands (raw mode, on-glove calibration).
/// </summary>
public enum GloveFirmware
{
    Unknown, // not asked yet / still waiting for an answer
    Standard,       // LucidGloves firmware that doesn't answer (LucidVR stock P4/P5, DieKatzchen's katzmod, ...)
    HelperFirmware, // OpenGloves Helper firmware (answers ZInfo; 4.2-katzmod builds too)
}

public enum GloveStatus
{
    Off,
    Searching,
    ConnectedNoData,
    Streaming,
    Error,
}

/// <summary>
/// Everything for one hand: glove connection → decode → processing → driver link, plus metrics, history,
/// recording, force feedback/haptics routing and the legacy pipes.
/// </summary>
public sealed class HandSession : IDisposable
{
    private readonly object _connectionLock = new object();

    private readonly Timer _watchdog;

    private readonly ForceFeedbackPipeServer _forceFeedbackPipe;

    private IGloveConnection? _connection;

    private bool _legacyPipesEnabled;

    private readonly ConcurrentQueue<string> _recentLines = new ConcurrentQueue<string>();

    private bool _autoRangeActive;

    private readonly float[] _autoRangeMin = new float[10];

    private readonly float[] _autoRangeMax = new float[10];

    private volatile bool _lastPacketWasRaw;
    private int _highestValueSeen;
    private volatile bool _gloveSendsLegacy;
    private int _rangePacketsSeen;

    private bool _lastWantRaw;

    private bool _infoRequested;
    private int _infoAttempts;
    private DateTime _lastInfoRequest = DateTime.MinValue;

    // ZInfo is sent up to this many times, this far apart; no answer by then = stock firmware
    private const int InfoAttempts = 3;
    private static readonly TimeSpan InfoRetryInterval = TimeSpan.FromSeconds(1.5);

    private int _rawRequestAttempts;

    private DateTime _lastRawRequest = DateTime.MinValue;

    private bool _circlesSent;

    private readonly ConcurrentQueue<string> _gloveReplies = new ConcurrentQueue<string>();

    private int _circleSendsRunning;

    private DateTime _lastErrorLog = DateTime.MinValue;

    private bool _splayCaptureActive;

    private readonly List<double>[] _capturedAngles = (from _ in Enumerable.Range(0, 5)
        select new List<double>()).ToArray();

    public HandSide Hand { get; }

    public HandSettings Settings { get; private set; }

    public DriverLink DriverLink { get; }

    public SignalProcessor Processor { get; } = new SignalProcessor();


    public LinkMetrics Metrics { get; } = new LinkMetrics();


    public FrameHistory History { get; } = new FrameHistory();


    public LineRecorder Recorder { get; } = new LineRecorder();


    public IGloveConnection? Connection
    {
        get
        {
            lock (_connectionLock)
            {
                return _connection;
            }
        }
    }

    public GloveStatus Status { get; private set; }

    public bool GloveLive { get; private set; }

    public bool ForceFeedbackPipeConnected => _forceFeedbackPipe.ClientConnected;

    public string? LastOutput { get; private set; }

    public RawSensorMixer Mixer { get; } = new RawSensorMixer();


    public string? GloveInfo { get; private set; }

    public GloveFirmware Firmware { get; private set; }

    // helper-firmware-only features (raw sensor mode, fitting circles, calibration stored on the glove)
    public bool SupportsHelperCommands => Firmware == GloveFirmware.HelperFirmware;

    public int? GloveCalibratedFingers { get; private set; }

    public string? LastGloveReply { get; private set; }

    public string? RawModeProblem { get; private set; }

    public bool RawModeActive
    {
        get
        {
            if (GloveLive)
            {
                return _lastPacketWasRaw;
            }
            return false;
        }
    }

    public HapticPayload? LastHaptic { get; private set; }

    public DateTime LastHapticTime { get; private set; }

    public Func<HandSettings, IGloveConnection?>? ConnectionFactory { get; set; }

    public string[] RecentLines => _recentLines.ToArray();

    public bool AutoRangeActive => _autoRangeActive;

    public bool SplayCaptureActive => _splayCaptureActive;

    public HandSession(HandSide hand, HandSettings settings, string helperVersion)
    {
        HandSession handSession = this;
        Hand = hand;
        Settings = settings;
        DriverLink = new DriverLink(hand, helperVersion);
        DriverLink.ForceFeedbackReceived += delegate(short[] values)
        {
            handSession.SendForceFeedback(values, "driver");
        };
        DriverLink.HapticReceived += OnHaptic;
        DriverLink.StateChanged += delegate(DriverLinkState state)
        {
            Log.Info($"{hand.ToDisplayName()}: driver link {state}");
        };
        _forceFeedbackPipe = new ForceFeedbackPipeServer(hand);
        _forceFeedbackPipe.ForceFeedbackReceived += delegate(short[] values)
        {
            handSession.SendForceFeedback(values, "game pipe");
        };
        _watchdog = new Timer(delegate
        {
            handSession.Guard(handSession.CheckLiveness);
        }, null, 100, 100);
    }

    public List<string>? BuildGloveCalibrationCommands()
    {
        RawSensorSettings raw = Settings.Raw;
        raw.EnsureSize();
        List<string> commands = new List<string>();
        int fingers = 0;
        for (int finger = 0; finger < 5; finger++)
        {
            bool hasCircle = raw.SinMax[finger] > raw.SinMin[finger] && raw.CosMax[finger] > raw.CosMin[finger];
            ChannelSettings channel = Settings.Curl[finger];
            float open = channel.Invert ? channel.Max : channel.Min;
            float closed = channel.Invert ? channel.Min : channel.Max;
            if (!hasCircle || Math.Abs(closed - open) < 0.001f)
            {
                commands.Add($"ZCurl {finger} 0 0 0 0");
                continue;
            }
            commands.Add($"ZCircle {finger} {raw.SinMin[finger]} {raw.SinMax[finger]} {raw.CosMin[finger]} {raw.CosMax[finger]}");
            int mode = (raw.WrapAngle[finger].HasValue ? 1 : 2);
            int wrap = (int)Math.Round(raw.WrapAngle[finger].GetValueOrDefault() * 1000.0);
            commands.Add($"ZCurl {finger} {mode} {wrap} {(int)Math.Round(open * 1000f)} {(int)Math.Round(closed * 1000f)}");
            fingers++;
            if (mode == 2 && Mixer.FirmwareTurnZero(finger) is { } zero)
                commands.Add($"ZZero {finger} {zero}");
            ChannelSettings splay = Settings.Splay[finger];
            commands.Add((Settings.SplayEnabled && splay.Max > splay.Min) ? $"ZSplay {finger} {ToRaw(splay.Min)} {ToRaw(splay.Max)} {ToRaw(splay.Center ?? ((splay.Min + splay.Max) / 2f))}" : $"ZSplay {finger} 1 0 0");
        }
        if (fingers == 0)
        {
            return null;
        }
        commands.Add("ZSaveCal");
        commands.Add("ZInfo");
        return commands;
        int ToRaw(float value)
        {
            return (int)Math.Round((value / 2f + 0.5f) * (float)Settings.MaxAnalogValue);
        }
    }

    public async Task<bool> SendConfirmedAsync(string command, int attempts = 4, int timeoutMs = 500)
    {
        string[] parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string name = parts[0][1..].ToLowerInvariant();
        string expected = name == "info" ? "Z:info" : "Z:ok " + name;
        // per-finger commands are confirmed with the finger number ("Z:ok circle 2")
        string? finger = parts.Length > 1 && int.TryParse(parts[1], out _) ? parts[1] : null;
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            while (_gloveReplies.TryDequeue(out _))
            {
            }
            if (!Write(command + "\n"))
            {
                return false;
            }
            Stopwatch stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < timeoutMs)
            {
                await Task.Delay(10);
                string reply;
                while (_gloveReplies.TryDequeue(out reply))
                {
                    if (reply.StartsWith("Z:error"))
                    {
                        Log.Warn($"{Hand.ToDisplayName()}: glove rejected {command}: {reply[2..]}");
                        return false;
                    }
                    if (reply.StartsWith(expected))
                    {
                        string[] replyParts = reply.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (finger == null || replyParts.Length < 3 || !int.TryParse(replyParts[2], out _) || replyParts[2] == finger)
                        {
                            return true;
                        }
                    }
                }
            }
        }
        Log.Warn($"{Hand.ToDisplayName()}: glove never confirmed {command} ({attempts} tries)");
        return false;
    }

    public async Task<bool> ApplyCalibrationToGloveAsync()
    {
        List<string> commands = BuildGloveCalibrationCommands();
        if (commands == null || Connection == null)
        {
            return false;
        }
        foreach (string command in commands)
        {
            if (!await SendConfirmedAsync(command))
            {
                Log.Warn($"{Hand.ToDisplayName()}: calibration NOT fully applied - {command} didn't get through. The glove keeps its previous calibration until this succeeds.");
                return false;
            }
        }
        Settings.GloveCurlOpen = new float?[5];
        Settings.GloveCurlClosed = new float?[5];
        // remember the ends sent, so glove values can be mapped back and later edits apply live
        foreach (string curlCommand in commands.Where(command => command.StartsWith("ZCurl ")))
        {
            string[] curlParts = curlCommand.Split(' ');
            int curlFinger = int.Parse(curlParts[1]);
            if (curlParts[2] != "0")
            {
                Settings.GloveCurlOpen[curlFinger] = int.Parse(curlParts[4]) / 1000f;
                Settings.GloveCurlClosed[curlFinger] = int.Parse(curlParts[5]) / 1000f;
            }
        }
        Settings.GloveSplayMin = new float?[5];
        Settings.GloveSplayCenter = new float?[5];
        Settings.GloveSplayMax = new float?[5];
        foreach (string splayCommand in commands.Where(command => command.StartsWith("ZSplay ")))
        {
            string[] parts = splayCommand.Split(' ');
            int finger = int.Parse(parts[1]);
            if (int.Parse(parts[3]) > int.Parse(parts[2]))
            {
                Settings.GloveSplayMin[finger] = ToNormalised(parts[2]);
                Settings.GloveSplayMax[finger] = ToNormalised(parts[3]);
                Settings.GloveSplayCenter[finger] = ToNormalised(parts[4]);
            }
        }
        Settings.GloveHasAppCalibration = true;
        Settings.Raw.Enabled = false;
        Log.Info($"{Hand.ToDisplayName()}: calibration applied to the glove ({commands.Count} commands); finger maths now runs in the glove");
        return true;
        float ToNormalised(string value)
        {
            return ((float)int.Parse(value) / (float)Settings.MaxAnalogValue - 0.5f) * 2f;
        }
    }

    public void RemoveCalibrationFromGlove()
    {
        Write("ZClearCal\n");
        Settings.GloveHasAppCalibration = false;
        Log.Info(Hand.ToDisplayName() + ": app calibration removed from the glove");
    }

    public void SendSensorCircles()
    {
        RawSensorSettings raw = Settings.Raw;
        raw.EnsureSize();
        _circlesSent = true;
        if (!raw.LockSensorRange)
        {
            return;
        }
        List<string> commands = (from finger in Enumerable.Range(0, 5)
            where raw.SinMax[finger] > raw.SinMin[finger] && raw.CosMax[finger] > raw.CosMin[finger]
            select $"ZCircle {finger} {raw.SinMin[finger]} {raw.SinMax[finger]} {raw.CosMin[finger]} {raw.CosMax[finger]}").ToList();
        Task.Run(async delegate
        {
            while (Interlocked.CompareExchange(ref _circleSendsRunning, 1, 0) != 0)
            {
                await Task.Delay(20);
            }
            try
            {
                foreach (string command in commands)
                {
                    await SendConfirmedAsync(command);
                }
            }
            catch (Exception exception)
            {
                Log.Error(Hand.ToDisplayName() + ": sending sensor circles failed: " + exception.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _circleSendsRunning, 0);
            }
        });
    }

    public void Start(bool legacyPipesEnabled)
    {
        _legacyPipesEnabled = legacyPipesEnabled;
        DriverLink.Start();
        if (legacyPipesEnabled)
        {
            _forceFeedbackPipe.Start();
        }
        ApplyConnectionSettings();
    }

    /// <summary>(Re)creates the glove connection from the current settings.</summary>
    public void ApplyConnectionSettings(HandSettings? settings = null)
    {
        if (settings != null)
        {
            Settings = settings;
        }
        IGloveConnection old;
        lock (_connectionLock)
        {
            old = _connection;
            _connection = null;
        }
        if (old != null)
        {
            old.LineReceived -= OnLine;
            old.FrameReceived -= OnFrame;
            old.Dispose();
        }
        Metrics.Reset();
        Mixer.ResetRotation();
        GloveInfo = null;
        Firmware = GloveFirmware.Unknown;
        _infoAttempts = 0;
        _lastInfoRequest = DateTime.MinValue;
        LastGloveReply = null;
        RawModeProblem = null;
        _lastPacketWasRaw = false;
        _highestValueSeen = 0;
        _rangePacketsSeen = 0;
        _gloveSendsLegacy = false;
        History.Clear();
        IGloveConnection connection = (Settings.Enabled ? CreateConnection(Settings) : null);
        if (connection == null)
        {
            Status = GloveStatus.Off;
            Log.Info(Hand.ToDisplayName() + ": no glove source");
            return;
        }
        connection.LineReceived += OnLine;
        connection.FrameReceived += OnFrame;
        connection.StateChanged += delegate(ConnectionState state)
        {
            Log.Info($"{Hand.ToDisplayName()}: {connection.Description} {state}" + ((connection.LastError != null && state != ConnectionState.Connected) ? (" - " + connection.LastError) : ""));
        };
        lock (_connectionLock)
        {
            _connection = connection;
        }
        Log.Info(Hand.ToDisplayName() + ": starting " + connection.Description);
        connection.Start();
    }

    private IGloveConnection? CreateConnection(HandSettings settings)
    {
        if (ConnectionFactory != null)
        {
            return ConnectionFactory(settings);
        }
        return settings.Connection switch
        {
            ConnectionType.Serial => new SerialGloveConnection(settings.SerialPort, settings.BaudRate, settings.AssertDtr, settings.AssertRts), 
            ConnectionType.BluetoothLe => new BleGloveConnection(string.IsNullOrWhiteSpace(settings.BleName) ? ("lucidgloves-" + Hand.ToPipeName()) : settings.BleName), 
            ConnectionType.BluetoothClassic => new BluetoothClassicGloveConnection(string.IsNullOrWhiteSpace(settings.BluetoothName) ? ("lucidgloves-" + Hand.ToPipeName()) : settings.BluetoothName), 
            ConnectionType.Simulated => new SimulatedGloveConnection(settings.MaxAnalogValue), 
            ConnectionType.Replay => string.IsNullOrWhiteSpace(settings.ReplayPath) ? null : new ReplayGloveConnection(settings.ReplayPath), 
            ConnectionType.ExternalPipe => _legacyPipesEnabled ? new LegacyInputPipeConnection(Hand) : null, 
            _ => null, 
        };
    }

    public void Reconnect()
    {
        Log.Info(Hand.ToDisplayName() + ": reconnect requested");
        Connection?.Reconnect();
    }

    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            if (!(DateTime.UtcNow - _lastErrorLog < TimeSpan.FromSeconds(5.0)))
            {
                _lastErrorLog = DateTime.UtcNow;
                Log.Error($"{Hand.ToDisplayName()}: processing error: {exception}");
            }
        }
    }

    private void OnLine(string line)
    {
        string line2 = line;
        Guard(delegate
        {
            HandleLine(line2);
        });
    }

    public const int NanoAnalogMax = 1023, Esp32AnalogMax = 4095;
    private const int RangeDetectionPackets = 200;

    /// <summary>
    /// Stock firmware sends 0..ANALOG_MAX: 1023 on an Arduino Nano (and in old Prototype 3 firmware, where it is set by
    /// hand), 4095 on an ESP32, and it can't tell us which. The joystick always sits near ANALOG_MAX/2 (even when blank),
    /// so the highest value seen settles it within a second. Only flips between the two defaults, never a custom value.
    /// </summary>
    private void DetectValueRange(GloveFrame frame)
    {
        if (Firmware != GloveFirmware.Standard) return;
        foreach (var pair in frame.RawValues)
            if (pair.Key is "A" or "B" or "C" or "D" or "E" or "F" or "G" && pair.Value > _highestValueSeen) _highestValueSeen = pair.Value;
        _rangePacketsSeen++;

        int current = Settings.MaxAnalogValue;
        if (current == NanoAnalogMax && _highestValueSeen > NanoAnalogMax)
        {
            Settings.MaxAnalogValue = Esp32AnalogMax;
            Log.Info($"{Hand.ToDisplayName()}: glove sent {_highestValueSeen} - values go to {Esp32AnalogMax} (ESP32), max analog value set to {Esp32AnalogMax}");
        }
        else if (current == Esp32AnalogMax && _rangePacketsSeen >= RangeDetectionPackets && _highestValueSeen <= NanoAnalogMax
                 && frame.RawValues.ContainsKey("F") && _highestValueSeen > 0)
        {
            Settings.MaxAnalogValue = NanoAnalogMax;
            Log.Info($"{Hand.ToDisplayName()}: nothing above {NanoAnalogMax} in {_rangePacketsSeen} packets - Arduino Nano range, max analog value set to {NanoAnalogMax}");
        }
    }

    private void HandleLine(string line)
    {
        long ticks = DateTime.UtcNow.Ticks;
        Recorder.Record(line);
        AddRecentLine(line);
        if (line.StartsWith("Z:"))
        {
            HandleGloveReply(line);
            return;
        }
        if (!AlphaEncoding.TryDecode(line, Settings.MaxAnalogValue, out GloveFrame raw))
        {
            if (line.StartsWith('Z') || line.Contains("(Z"))
            {
                Log.Info(Hand.ToDisplayName() + ": glove info: " + line);
            }
            else
            {
                Metrics.RecordParseError(line);
            }
            return;
        }
        raw.TimestampTicks = ticks;
        Metrics.RecordPacket(line, ticks);
        _gloveSendsLegacy = line.Contains('&');
        DetectValueRange(raw);
        HandleFrame(raw);
        // stock firmware with force feedback waits up to 1 s for a line after every packet (Serial.readBytesUntil):
        // answer each packet so it keeps streaming. Serial-style links only (stock firmware has no BLE).
        if (Settings.KeepAliveNewline && Connection?.Type is ConnectionType.Serial or ConnectionType.BluetoothClassic)
        {
            Connection.Write("\n");
        }
    }

    private void AddRecentLine(string line)
    {
        _recentLines.Enqueue(line);
        while (_recentLines.Count > 200)
        {
            _recentLines.TryDequeue(out string _);
        }
    }

    private void OnFrame(GloveFrame raw)
    {
        GloveFrame raw2 = raw;
        Guard(delegate
        {
            HandleExternalFrame(raw2);
        });
    }

    private void HandleExternalFrame(GloveFrame raw)
    {
        AddRecentLine($"[pipe] curl {string.Join(' ', raw.Curl.Select((float value) => value.ToString("F2", CultureInfo.InvariantCulture)))} buttons {raw.Buttons}");
        raw.TimestampTicks = DateTime.UtcNow.Ticks;
        Metrics.RecordPacket(null, raw.TimestampTicks);
        HandleFrame(raw);
    }

    private void HandleFrame(GloveFrame raw)
    {
        _lastPacketWasRaw = Mixer.Apply(raw, Settings.Raw, Settings.MaxAnalogValue);
        SignalProcessor.UndoGloveCurlRange(raw, Settings);
        if (_autoRangeActive || _splayCaptureActive)
        {
            TrackAutoRange(raw);
        }
        GloveFrame processed = Processor.Process(raw, Settings);
        History.Add(raw, processed);
        if (GloveLive)
        {
            DriverLink driverLink = DriverLink;
            HandFramePayload frame = processed.ToPayload();
            driverLink.SendFrame(in frame);
        }
    }

    private void CheckLiveness()
    {
        IGloveConnection connection = Connection;
        if (connection == null)
        {
            Status = GloveStatus.Off;
            SetLive(live: false);
            return;
        }
        long lastPacket = Metrics.LastPacketTicks;
        bool fresh = lastPacket != 0L && DateTime.UtcNow.Ticks - lastPacket < TimeSpan.FromSeconds(Math.Max(0.1, Settings.StaleTimeoutSeconds)).Ticks;
        GloveStatus status;
        switch (connection.State)
        {
        case ConnectionState.Connected:
            status = (fresh ? GloveStatus.Streaming : GloveStatus.ConnectedNoData);
            break;
        case ConnectionState.Searching:
        case ConnectionState.Connecting:
            status = GloveStatus.Searching;
            break;
        case ConnectionState.Error:
            status = GloveStatus.Error;
            break;
        default:
            status = GloveStatus.Off;
            break;
        }
        Status = status;
        // a legacy pipe client streaming counts as live even though the "connection" is a server
        SetLive(fresh && (connection.State == ConnectionState.Connected || connection.Type == ConnectionType.ExternalPipe));
        if (GloveLive)
        {
            ManageGloveCommands(connection);
        }
    }

    private static bool AcceptsCommands(IGloveConnection connection)
    {
        ConnectionType type = connection.Type;
        if ((uint)(type - 1) <= 3u)
        {
            return true;
        }
        return false;
    }

    private void ManageGloveCommands(IGloveConnection connection)
    {
        if (!AcceptsCommands(connection))
        {
            return;
        }
        if (Firmware == GloveFirmware.Unknown && DateTime.UtcNow - _lastInfoRequest >= InfoRetryInterval)
        {
            if (_infoAttempts < InfoAttempts)
            {
                _infoRequested = true;
                _infoAttempts++;
                _lastInfoRequest = DateTime.UtcNow;
                Write("ZInfo\n");
            }
            else
            {
                Firmware = GloveFirmware.Standard;
                Log.Info($"{Hand.ToDisplayName()}: no reply to ZInfo - treating the glove as standard LucidGloves firmware (raw mode and on-glove calibration are off)");
            }
        }

        bool wantRaw = Settings.Raw.Enabled;
        if (Firmware != GloveFirmware.HelperFirmware)
        {
            // stock firmware can't do raw mode; never send it Z commands it would read as force feedback values
            RawModeProblem = wantRaw && Firmware == GloveFirmware.Standard
                ? "This glove runs standard LucidGloves firmware: the finger maths runs on the glove. Raw sensor mode needs the OpenGloves Helper firmware (Port my firmware)."
                : null;
            return;
        }

        if (wantRaw != _lastWantRaw)
        {
            _lastWantRaw = wantRaw;
            _rawRequestAttempts = 0;
        }
        if (wantRaw == _lastPacketWasRaw)
        {
            _rawRequestAttempts = 0;
            RawModeProblem = null;
            if (wantRaw && !_circlesSent)
            {
                SendSensorCircles();
            }
        }
        else if (!(DateTime.UtcNow - _lastRawRequest < TimeSpan.FromSeconds(1.5)))
        {
            if (_rawRequestAttempts >= 8)
            {
                RawModeProblem = (wantRaw ? "Glove didn't switch to raw mode (firmware too old?)" : "Glove is still sending raw data");
                return;
            }
            _rawRequestAttempts++;
            _lastRawRequest = DateTime.UtcNow;
            Write(wantRaw ? "ZRaw 1\n" : "ZRaw 0\n");
        }
    }

    private void HandleGloveReply(string line)
    {
        LastGloveReply = line;
        _gloveReplies.Enqueue(line);
        string result;
        while (_gloveReplies.Count > 64)
        {
            _gloveReplies.TryDequeue(out result);
        }
        if (line.StartsWith("Z:info "))
        {
            result = line;
            int length = "Z:info ".Length;
            GloveInfo = result.Substring(length, result.Length - length);
            if (Firmware != GloveFirmware.HelperFirmware) Log.Info($"{Hand.ToDisplayName()}: OpenGloves Helper firmware detected ({GloveInfo})");
            Firmware = GloveFirmware.HelperFirmware;
            Match match = Regex.Match(GloveInfo, "appcal=(\\d+)");
            GloveCalibratedFingers = (match.Success ? new int?(int.Parse(match.Groups[1].Value)) : null);
            if (GloveCalibratedFingers == 0 && Settings.GloveHasAppCalibration)
            {
                Settings.GloveHasAppCalibration = false;
                Log.Warn(Hand.ToDisplayName() + ": the glove has no calibration from this app any more (appcal=0) - glove mode is using its own onboard calibration. Apply calibration to glove again.");
            }
        }
        string text = Hand.ToDisplayName();
        result = line;
        Log.Info(text + ": glove says " + result.Substring(2, result.Length - 2));
    }

    private void SetLive(bool live)
    {
        if (GloveLive != live)
        {
            GloveLive = live;
            if (!live)
            {
                _circlesSent = false;
                _infoRequested = false;
                _infoAttempts = 0;
                _lastInfoRequest = DateTime.MinValue;
                Firmware = GloveFirmware.Unknown;
                _rawRequestAttempts = 0;
            }
            DriverLink.SetGloveConnected(live);
            Log.Info(Hand.ToDisplayName() + ": glove " + (live ? "live" : "not live"));
        }
    }

    // last force feedback values (0..1000 per finger) a game asked for, for the live view
    public short[]? LastForceFeedback { get; private set; }
    public DateTime LastForceFeedbackTime { get; private set; }

    public void SendForceFeedback(short[] values, string source)
    {
        LastForceFeedback = (short[])values.Clone();
        LastForceFeedbackTime = DateTime.UtcNow;
        if (Settings.ForceFeedbackEnabled)
        {
            // firmware built with ENCODE_LEGACY reads servo values as "a&b&c&d&e" (strtok on '&'), not "A..B..C.."
            Write(_gloveSendsLegacy ? AlphaEncoding.EncodeLegacyForceFeedback(values) : AlphaEncoding.EncodeForceFeedback(values));
        }
    }

    private void OnHaptic(HapticPayload haptic)
    {
        LastHaptic = haptic;
        LastHapticTime = DateTime.UtcNow;
        // legacy firmware has no vibration and would read the line as servo values (thumb = 0)
        if (Settings.HapticsEnabled && !_gloveSendsLegacy)
        {
            Write(AlphaEncoding.EncodeHaptic(haptic.Frequency, haptic.DurationSeconds, haptic.Amplitude));
        }
    }

    /// <summary>Sends a raw command line to the firmware (newline appended if missing).</summary>
    public bool SendCommand(string command)
    {
        if (!command.EndsWith('\n'))
        {
            command += "\n";
        }
        bool ok = Write(command);
        Log.Info($"{Hand.ToDisplayName()}: command {command.Trim()} {(ok ? "sent" : "failed (not connected)")}");
        return ok;
    }

    private bool Write(string data)
    {
        LastOutput = data.TrimEnd('\n');
        return Connection?.Write(data) ?? false;
    }

    public void StartAutoRange()
    {
        Array.Fill(_autoRangeMin, float.MaxValue);
        Array.Fill(_autoRangeMax, float.MinValue);
        List<double>[] capturedAngles = _capturedAngles;
        for (int i = 0; i < capturedAngles.Length; i++)
        {
            capturedAngles[i].Clear();
        }
        _autoRangeActive = true;
    }

    /// <summary>Stops capture and writes the observed min/max into the curl (and splay, if present) ranges.</summary>
    public bool FinishAutoRange()
    {
        _autoRangeActive = false;
        bool applied = false;
        for (int finger = 0; finger < 5; finger++)
        {
            if (Settings.Raw.Enabled)
            {
                (float, float)? tuple = RawSensorMixer.ApplyCapturedTravel(finger, Settings.Raw, _capturedAngles[finger]);
                if (tuple.HasValue)
                {
                    (float, float) travel = tuple.GetValueOrDefault();
                    SetFullRange(finger, travel.Item1, travel.Item2);
                    applied = true;
                    continue;
                }
            }
            if (_autoRangeMax[finger] - _autoRangeMin[finger] > 0.02f)
            {
                SetFullRange(finger, _autoRangeMin[finger], _autoRangeMax[finger]);
                applied = true;
            }
        }
        return applied;
    }

    private void SetFullRange(int finger, float min, float max)
    {
        EnsureFullRangeSize();
        Settings.Curl[finger].Min = min;
        Settings.Curl[finger].Max = max;
        Settings.CurlFullMin[finger] = min;
        Settings.CurlFullMax[finger] = max;
    }

    private void EnsureFullRangeSize()
    {
        if (Settings.CurlFullMin.Length != 5)
        {
            Settings.CurlFullMin = new float?[5];
        }
        if (Settings.CurlFullMax.Length != 5)
        {
            Settings.CurlFullMax = new float?[5];
        }
    }

    public (float Min, float Max) FullRange(int finger)
    {
        EnsureFullRangeSize();
        ChannelSettings channel = Settings.Curl[finger];
        return (Min: Settings.CurlFullMin[finger] ?? Math.Min(channel.Min, channel.Max), Max: Settings.CurlFullMax[finger] ?? Math.Max(channel.Min, channel.Max));
    }

    public void ClearCurlEndpoints()
    {
        EnsureFullRangeSize();
        Settings.Raw.EnsureSize();
        for (int finger = 0; finger < 5; finger++)
        {
            ChannelSettings channel = Settings.Curl[finger];
            // back to the full captured range, keeping the direction (Min > Max = this finger runs the other way)
            if (Settings.CurlFullMin[finger] is { } fullMin && Settings.CurlFullMax[finger] is { } fullMax)
                (channel.Min, channel.Max) = channel.Min <= channel.Max ? (fullMin, fullMax) : (fullMax, fullMin);
            Settings.Raw.OpenAngle[finger] = null;
            Settings.Raw.ClosedAngle[finger] = null;
        }
        Log.Info(Hand.ToDisplayName() + ": open/closed positions removed; using the captured range");
    }

    public void StartSplayCapture()
    {
        Array.Fill(_autoRangeMin, float.MaxValue, 5, 5);
        Array.Fill(_autoRangeMax, float.MinValue, 5, 5);
        _splayCaptureActive = true;
    }

    public int FinishSplayCapture()
    {
        _splayCaptureActive = false;
        int applied = 0;
        for (int finger = 0; finger < 5; finger++)
        {
            float min = _autoRangeMin[5 + finger];
            float max = _autoRangeMax[5 + finger];
            if (max - min < 0.02f)
            {
                continue;
            }
            ChannelSettings channel = Settings.Splay[finger];
            channel.Min = min;
            channel.Max = max;
            if (channel.Center is { } center && (center <= min || center >= max))
                channel.Center = null; // the old centre is outside the new range
            applied++;
        }
        Log.Info($"{Hand.ToDisplayName()}: splay range captured for {applied} fingers");
        return applied;
    }

    public (float Min, float Max)? SplayCaptureProgress(int finger)
    {
        if (!_splayCaptureActive || !(_autoRangeMax[5 + finger] >= _autoRangeMin[5 + finger]))
        {
            return null;
        }
        return (_autoRangeMin[5 + finger], _autoRangeMax[5 + finger]);
    }

    public bool SetSplayCenter()
    {
        long since = DateTime.UtcNow.Ticks - TimeSpan.FromMilliseconds(300.0).Ticks;
        List<(GloveFrame, GloveFrame)> recent = (from entry in History.Snapshot()
            where entry.Raw.TimestampTicks >= since && entry.Raw.HasSplay
            select entry).ToList();
        if (recent.Count == 0)
        {
            return false;
        }
        int finger;
        for (finger = 0; finger < 5; finger++)
        {
            Settings.Splay[finger].Center = recent.Average<(GloveFrame, GloveFrame)>(((GloveFrame Raw, GloveFrame Processed) entry) => entry.Raw.Splay[finger]);
        }
        Log.Info(Hand.ToDisplayName() + ": splay centre set");
        return true;
    }

    public bool SetCurlEndpoint(bool open)
    {
        long since = DateTime.UtcNow.Ticks - TimeSpan.FromMilliseconds(300.0).Ticks;
        List<(GloveFrame, GloveFrame)> recent = (from entry in History.Snapshot()
            where entry.Raw.TimestampTicks >= since
            select entry).ToList();
        if (recent.Count == 0)
        {
            return false;
        }
        EnsureFullRangeSize();
        int finger;
        for (finger = 0; finger < 5; finger++)
        {
            if (!Settings.CurlFullMin[finger].HasValue || !Settings.CurlFullMax[finger].HasValue)
            {
                // keep the full range from before the first set point, so Remove open/closed can go back to it
                var (fullMin, fullMax) = FullRange(finger);
                Settings.CurlFullMin[finger] = fullMin;
                Settings.CurlFullMax[finger] = fullMax;
            }
            float average = recent.Average<(GloveFrame, GloveFrame)>(((GloveFrame Raw, GloveFrame Processed) entry) => entry.Raw.Curl[finger]);
            if (open)
            {
                Settings.Curl[finger].Min = average;
            }
            else
            {
                Settings.Curl[finger].Max = average;
            }
            if (!RawModeActive)
            {
                continue;
            }
            if (Mixer.CurrentAngle(finger, Settings.Raw) is { } angle)
            {
                if (open)
                {
                    Settings.Raw.OpenAngle[finger] = angle;
                }
                else
                {
                    Settings.Raw.ClosedAngle[finger] = angle;
                }
            }
        }
        Log.Info($"{Hand.ToDisplayName()}: {(open ? "open" : "closed")} position set from {recent.Count} samples");
        return true;
    }

    public (float Min, float Max)? AutoRangeProgress(int finger)
    {
        if (!_autoRangeActive || !(_autoRangeMax[finger] >= _autoRangeMin[finger]))
        {
            return null;
        }
        return (_autoRangeMin[finger], _autoRangeMax[finger]);
    }

    private void TrackAutoRange(GloveFrame raw)
    {
        if (_autoRangeActive && raw.IsRawSensorFrame)
        {
            for (int finger2 = 0; finger2 < 5; finger2++)
            {
                RawSensorMixer.FingerDiagnostics diagnostics = Mixer.Diagnostics[finger2];
                if (diagnostics.SingleTurn && !diagnostics.LastWasGlitch)
                {
                    _capturedAngles[finger2].Add(diagnostics.Angle);
                }
            }
        }
        for (int finger = 0; finger < 5; finger++)
        {
            _autoRangeMin[finger] = Math.Min(_autoRangeMin[finger], raw.Curl[finger]);
            _autoRangeMax[finger] = Math.Max(_autoRangeMax[finger], raw.Curl[finger]);
            if (raw.HasSplay)
            {
                _autoRangeMin[5 + finger] = Math.Min(_autoRangeMin[5 + finger], raw.Splay[finger]);
                _autoRangeMax[5 + finger] = Math.Max(_autoRangeMax[5 + finger], raw.Splay[finger]);
            }
        }
    }

    public void Dispose()
    {
        _watchdog.Dispose();
        lock (_connectionLock)
        {
            _connection?.Dispose();
            _connection = null;
        }
        _forceFeedbackPipe.Dispose();
        DriverLink.Dispose();
        Recorder.Dispose();
    }
}
