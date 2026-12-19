using System.Globalization;

namespace OpenGlovesHelper.Core.Connections;

/// <summary>
/// Plays back a recording made by <see cref="Diagnostics.LineRecorder"/> ("milliseconds\tline" per row) with its
/// original timing, looping forever.
/// </summary>
public sealed class ReplayGloveConnection : GloveConnectionBase
{
    private readonly string _path;
    private Thread? _thread;
    private volatile bool _running;

    public ReplayGloveConnection(string path)
    {
        _path = path;
    }

    public override ConnectionType Type => ConnectionType.Replay;
    public override string Description => $"Replay {Path.GetFileName(_path)}";

    public static List<(long Milliseconds, string Line)> Load(string path)
    {
        var rows = new List<(long, string)>();
        foreach (var row in File.ReadLines(path))
        {
            int tab = row.IndexOf('\t');
            if (tab <= 0) continue;
            if (!long.TryParse(row.AsSpan(0, tab), NumberStyles.Integer, CultureInfo.InvariantCulture, out long milliseconds)) continue;
            rows.Add((milliseconds, row[(tab + 1)..]));
        }

        return rows;
    }

    public override void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "Replay" };
        _thread.Start();
    }

    public override void Stop()
    {
        _running = false;
        _thread?.Join(1000);
        _thread = null;
        SetState(ConnectionState.Stopped);
    }

    public override bool Write(string data) => _running;

    private void Run()
    {
        List<(long Milliseconds, string Line)> rows;
        try
        {
            rows = Load(_path);
        }
        catch (Exception exception)
        {
            SetState(ConnectionState.Error, exception.Message);
            return;
        }

        if (rows.Count == 0)
        {
            SetState(ConnectionState.Error, "Recording is empty");
            return;
        }

        SetState(ConnectionState.Connected);
        while (_running)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            long start = rows[0].Milliseconds;
            foreach (var (milliseconds, line) in rows)
            {
                if (!_running) return;
                long wait = milliseconds - start - stopwatch.ElapsedMilliseconds;
                if (wait > 0) Thread.Sleep((int)wait);
                RaiseLine(line);
            }
        }
    }
}
