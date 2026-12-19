namespace OpenGlovesHelper.Core.Connections;

public enum ConnectionState
{
    Stopped,
    Searching,
    Connecting,
    Connected,
    Error,
}

public enum ConnectionType
{
    None,
    Serial,
    BluetoothLe,
    BluetoothClassic,
    Simulated,
    Replay,
    ExternalPipe,
}

/// <summary>
/// A line-based transport to one glove. Implementations own their own threads, reconnect on their own
/// while started, and raise events from background threads.
/// </summary>
public interface IGloveConnection : IDisposable
{
    ConnectionType Type { get; }
    ConnectionState State { get; }
    string Description { get; }
    string? LastError { get; }

    event Action<string>? LineReceived;

    // For sources that deliver already-decoded frames (e.g. the legacy input pipe) instead of text lines.
    event Action<Model.GloveFrame>? FrameReceived;

    event Action<ConnectionState>? StateChanged;

    void Start();
    void Stop();

    // Tears down the current link and reconnects (no-op for sources that have nothing to reconnect).
    void Reconnect();

    // Best effort; returns false if not connected.
    bool Write(string data);
}

/// <summary>Shared state/event plumbing for connections.</summary>
public abstract class GloveConnectionBase : IGloveConnection
{
    private ConnectionState _state = ConnectionState.Stopped;

    public abstract ConnectionType Type { get; }
    public abstract string Description { get; }
    public string? LastError { get; protected set; }

    public ConnectionState State => _state;

    public event Action<string>? LineReceived;
    public event Action<Model.GloveFrame>? FrameReceived;
    public event Action<ConnectionState>? StateChanged;

    protected void SetState(ConnectionState state, string? error = null)
    {
        if (error != null) LastError = error;
        if (_state == state) return;
        _state = state;
        StateChanged?.Invoke(state);
    }

    protected void RaiseLine(string line) => LineReceived?.Invoke(line);

    protected void RaiseFrame(Model.GloveFrame frame) => FrameReceived?.Invoke(frame);

    public abstract void Start();
    public abstract void Stop();
    public virtual void Reconnect() { }
    public abstract bool Write(string data);

    public virtual void Dispose() => Stop();
}

/// <summary>Accumulates bytes/chars and emits complete lines (without the terminator).</summary>
public sealed class LineAssembler
{
    private const int MaxLineLength = 1024;
    private readonly System.Text.StringBuilder _buffer = new();

    public void Append(ReadOnlySpan<char> chunk, Action<string> onLine)
    {
        foreach (char character in chunk)
        {
            if (character == '\n')
            {
                var line = _buffer.ToString().TrimEnd('\r');
                _buffer.Clear();
                if (line.Length > 0) onLine(line);
            }
            else if (_buffer.Length < MaxLineLength)
            {
                _buffer.Append(character);
            }
            else
            {
                _buffer.Clear(); // garbage without newlines; drop it
            }
        }
    }

    public void Reset() => _buffer.Clear();
}
