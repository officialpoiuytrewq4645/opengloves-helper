using System.Globalization;
using System.IO.Compression;
using OpenGlovesHelper.Core.Model;

namespace OpenGlovesHelper.Core.Diagnostics;

/// <summary>Records raw glove lines with timestamps ("milliseconds\tline"), replayable with ReplayGloveConnection.</summary>
public sealed class LineRecorder : IDisposable
{
    private readonly object _lock = new();
    private StreamWriter? _writer;
    private System.Diagnostics.Stopwatch? _stopwatch;

    public string? Path { get; private set; }
    public bool IsRecording => _writer != null;
    public long LinesRecorded { get; private set; }

    public void Start(string path)
    {
        lock (_lock)
        {
            StopLocked();
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            _writer = new StreamWriter(path, false) { AutoFlush = false };
            _stopwatch = System.Diagnostics.Stopwatch.StartNew();
            Path = path;
            LinesRecorded = 0;
        }
    }

    public void Record(string line)
    {
        lock (_lock)
        {
            if (_writer == null || _stopwatch == null) return;
            _writer.Write(_stopwatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture));
            _writer.Write('\t');
            _writer.WriteLine(line);
            LinesRecorded++;
        }
    }

    public void Stop()
    {
        lock (_lock) StopLocked();
    }

    private void StopLocked()
    {
        _writer?.Flush();
        _writer?.Dispose();
        _writer = null;
        _stopwatch = null;
    }

    public void Dispose() => Stop();
}

/// <summary>Packets/sec, parse errors, timing jitter.</summary>
public sealed class LinkMetrics
{
    private readonly object _lock = new();
    private readonly Queue<long> _packetTimes = new();
    private long _lastPacketTicks;
    private double _intervalMean;
    private double _intervalVariance;

    public long PacketsTotal { get; private set; }
    public long ParseErrors { get; private set; }
    public string? LastLine { get; private set; }
    public string? LastBadLine { get; private set; }
    public long LastPacketTicks => Interlocked.Read(ref _lastPacketTicks);

    public void RecordPacket(string? line, long ticks)
    {
        lock (_lock)
        {
            PacketsTotal++;
            LastLine = line;
            if (_lastPacketTicks != 0)
            {
                double intervalMs = (ticks - _lastPacketTicks) / (double)TimeSpan.TicksPerMillisecond;
                // exponential running mean/variance of the packet interval
                double delta = intervalMs - _intervalMean;
                _intervalMean += 0.05 * delta;
                _intervalVariance = 0.95 * (_intervalVariance + 0.05 * delta * delta);
            }

            Interlocked.Exchange(ref _lastPacketTicks, ticks);
            _packetTimes.Enqueue(ticks);
            while (_packetTimes.Count > 0 && ticks - _packetTimes.Peek() > TimeSpan.TicksPerSecond) _packetTimes.Dequeue();
        }
    }

    public void RecordParseError(string line)
    {
        lock (_lock)
        {
            ParseErrors++;
            LastBadLine = line;
        }
    }

    public int PacketsPerSecond
    {
        get
        {
            lock (_lock)
            {
                long now = DateTime.UtcNow.Ticks;
                while (_packetTimes.Count > 0 && now - _packetTimes.Peek() > TimeSpan.TicksPerSecond) _packetTimes.Dequeue();
                return _packetTimes.Count;
            }
        }
    }

    public double IntervalMeanMs
    {
        get { lock (_lock) return _intervalMean; }
    }

    public double IntervalJitterMs
    {
        get { lock (_lock) return Math.Sqrt(_intervalVariance); }
    }

    public void Reset()
    {
        lock (_lock)
        {
            PacketsTotal = 0;
            ParseErrors = 0;
            LastLine = null;
            LastBadLine = null;
            _packetTimes.Clear();
            _intervalMean = 0;
            _intervalVariance = 0;
            Interlocked.Exchange(ref _lastPacketTicks, 0);
        }
    }
}

/// <summary>Fixed-size history of frames for graphs and noise stats.</summary>
public sealed class FrameHistory
{
    private readonly object _lock = new();
    private readonly (GloveFrame Raw, GloveFrame Processed)[] _buffer;
    private int _next;
    private int _count;

    public FrameHistory(int capacity = 2000)
    {
        _buffer = new (GloveFrame, GloveFrame)[capacity];
    }

    public void Add(GloveFrame raw, GloveFrame processed)
    {
        lock (_lock)
        {
            _buffer[_next] = (raw, processed);
            _next = (_next + 1) % _buffer.Length;
            if (_count < _buffer.Length) _count++;
        }
    }

    public (GloveFrame Raw, GloveFrame Processed)[] Snapshot()
    {
        lock (_lock)
        {
            var result = new (GloveFrame, GloveFrame)[_count];
            int start = (_next - _count + _buffer.Length) % _buffer.Length;
            for (int i = 0; i < _count; i++) result[i] = _buffer[(start + i) % _buffer.Length];
            return result;
        }
    }

    public (GloveFrame Raw, GloveFrame Processed)? Latest
    {
        get
        {
            lock (_lock) return _count == 0 ? null : _buffer[(_next - 1 + _buffer.Length) % _buffer.Length];
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _count = 0;
            _next = 0;
        }
    }

    /// <summary>Standard deviation of each raw curl over the last <paramref name="samples"/> frames (noise floor at rest).</summary>
    public float[] CurlNoise(int samples = 200)
    {
        var frames = Snapshot();
        var result = new float[5];
        if (frames.Length < 2) return result;

        var recent = frames.Skip(Math.Max(0, frames.Length - samples)).ToArray();
        for (int finger = 0; finger < 5; finger++)
        {
            double mean = recent.Average(frame => frame.Raw.Curl[finger]);
            double variance = recent.Average(frame => Math.Pow(frame.Raw.Curl[finger] - mean, 2));
            result[finger] = (float)Math.Sqrt(variance);
        }

        return result;
    }
}

public static class DiagnosticsBundle
{
    /// <summary>Zips logs, settings and recent raw lines into one file for troubleshooting.</summary>
    public static string Create(string outputDirectory, string settingsJson, IEnumerable<(string Name, string Content)> extraFiles)
    {
        Directory.CreateDirectory(outputDirectory);
        var path = Path.Combine(outputDirectory, $"opengloves-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip");

        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        AddText(archive, "settings.json", settingsJson);
        AddText(archive, "log.txt", string.Join(Environment.NewLine, Log.Snapshot()));

        if (Log.FilePath != null)
        {
            var previous = System.IO.Path.ChangeExtension(Log.FilePath, ".previous.log");
            if (File.Exists(previous)) archive.CreateEntryFromFile(previous, "previous-session.log");
        }

        foreach (var (name, content) in extraFiles) AddText(archive, name, content);
        AddSteamVrLogs(archive);

        return path;
    }

    private static void AddSteamVrLogs(ZipArchive archive)
    {
        var steamLogs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam", "logs");
        foreach (var name in new[] { "vrserver.txt", "vrserver.previous.txt" })
        {
            var path = Path.Combine(steamLogs, name);
            if (!File.Exists(path)) continue;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                AddText(archive, "steamvr-" + name, reader.ReadToEnd());
            }
            catch
            {
                // log may be locked/rotating
            }
        }
    }

    private static void AddText(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }
}
