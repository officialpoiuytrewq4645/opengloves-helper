using System.IO.Pipes;
using OpenGlovesHelper.Core.Protocol;

namespace OpenGlovesHelper.Core.Driver;

public enum DriverLinkState
{
    Stopped,
    WaitingForDriver, // pipe not there: SteamVR not running or the driver isn't loaded
    Handshaking,
    Connected,
    Rejected, // protocol version mismatch
}

/// <summary>
/// Client side of the helper link pipe for one hand.
/// Frames are "latest wins": if the driver is slow, old frames are dropped instead of queueing (no lag backlog).
/// A heartbeat + glove state goes out every 250ms so the driver's watchdog can tell a dead helper from a quiet glove.
/// </summary>
public sealed class DriverLink : IDisposable
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(3);

    private readonly HandSide _hand;
    private readonly string _helperVersion;

    private readonly object _sendLock = new();
    private readonly Queue<byte[]> _controlMessages = new();
    private readonly AutoResetEvent _sendSignal = new(false);
    private HandFramePayload? _pendingFrame;

    private CancellationTokenSource? _cancellation;
    private Task? _task;
    private volatile bool _gloveConnected;
    private DriverLinkState _state = DriverLinkState.Stopped;

    public DriverLink(HandSide hand, string helperVersion)
    {
        _hand = hand;
        _helperVersion = helperVersion;
    }

    public DriverLinkState State => _state;
    public string? DriverVersion { get; private set; }
    public DriverStatusPayload? LastStatus { get; private set; }
    public DateTime LastStatusTime { get; private set; }
    public long FramesSent { get; private set; }

    public event Action<DriverLinkState>? StateChanged;
    public event Action<short[]>? ForceFeedbackReceived;
    public event Action<HapticPayload>? HapticReceived;

    public void Start()
    {
        if (_task != null) return;
        _cancellation = new CancellationTokenSource();
        _task = Task.Run(() => RunAsync(_cancellation.Token));
    }

    public void Stop()
    {
        _cancellation?.Cancel();
        _sendSignal.Set();
        try
        {
            _task?.Wait(3000);
        }
        catch (AggregateException)
        {
        }

        _task = null;
        _cancellation?.Dispose();
        _cancellation = null;
        SetState(DriverLinkState.Stopped);
    }

    public void Dispose()
    {
        Stop();
        _sendSignal.Dispose();
    }

    public void SetGloveConnected(bool connected)
    {
        if (_gloveConnected == connected) return;
        _gloveConnected = connected;
        QueueControl(StructSerializer.BuildMessage(MessageType.GloveState, new GloveStatePayload { GloveConnected = (byte)(connected ? 1 : 0) }));
    }

    public void SendFrame(in HandFramePayload frame)
    {
        if (_state != DriverLinkState.Connected) return;
        lock (_sendLock) _pendingFrame = frame;
        _sendSignal.Set();
    }

    public void RequestSettingsReload() => QueueControl(StructSerializer.BuildEmptyMessage(MessageType.ReloadSettings));

    public void SendPoseCalibration(PoseCalibrationAction action) =>
        QueueControl(StructSerializer.BuildMessage(MessageType.PoseCalibration, new PoseCalibrationPayload { Action = (byte)action }));

    public void SetTrackingReference(int deviceIndex) =>
        QueueControl(StructSerializer.BuildMessage(MessageType.SetTrackingReference, new SetTrackingReferencePayload { DeviceIndex = deviceIndex }));

    private void QueueControl(byte[] message)
    {
        lock (_sendLock)
        {
            if (_controlMessages.Count > 64) _controlMessages.Dequeue();
            _controlMessages.Enqueue(message);
        }

        _sendSignal.Set();
    }

    private void SetState(DriverLinkState state)
    {
        if (_state == state) return;
        _state = state;
        StateChanged?.Invoke(state);
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            SetState(DriverLinkState.WaitingForDriver);

            var pipe = new NamedPipeClientStream(".", HelperLinkProtocol.PipeName(_hand), PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(1000, token);
            }
            catch (TimeoutException)
            {
                await pipe.DisposeAsync();
                continue;
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync();
                return;
            }
            catch (IOException)
            {
                // pipe exists but busy (another helper instance connected)
                await pipe.DisposeAsync();
                await Task.Delay(1000, token).ContinueWith(_ => { });
                continue;
            }

            await using (pipe)
            {
                try
                {
                    pipe.ReadMode = PipeTransmissionMode.Message;
                    await RunConnectedAsync(pipe, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // driver went away (SteamVR closed) - loop and wait for it again
                }
            }

            LastStatus = null;
            if (_state == DriverLinkState.Rejected)
            {
                await Task.Delay(5000, token).ContinueWith(_ => { });
            }
        }
    }

    private async Task RunConnectedAsync(NamedPipeClientStream pipe, CancellationToken token)
    {
        SetState(DriverLinkState.Handshaking);
        lock (_sendLock)
        {
            _controlMessages.Clear();
            _pendingFrame = null;
        }

        var hello = new HelloPayload { ProtocolVersion = HelperLinkProtocol.ProtocolVersion };
        unsafe
        {
            StructSerializer.WriteFixedString(hello.HelperVersion, 32, _helperVersion);
        }

        WriteMessage(pipe, StructSerializer.BuildMessage(MessageType.Hello, hello));

        using var linkCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var handshakeDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readTask = Task.Run(() => ReadLoopAsync(pipe, handshakeDone, linkCancellation.Token));

        var completed = await Task.WhenAny(handshakeDone.Task, Task.Delay(HandshakeTimeout, token));
        if (completed != handshakeDone.Task || !handshakeDone.Task.Result)
        {
            linkCancellation.Cancel();
            if (_state != DriverLinkState.Rejected) SetState(DriverLinkState.WaitingForDriver);
            return;
        }

        SetState(DriverLinkState.Connected);

        // first thing the driver should know is whether the glove is there
        WriteMessage(pipe, StructSerializer.BuildMessage(MessageType.GloveState, new GloveStatePayload { GloveConnected = (byte)(_gloveConnected ? 1 : 0) }));

        var lastHeartbeat = DateTime.UtcNow;
        try
        {
            while (!token.IsCancellationRequested && pipe.IsConnected && !readTask.IsCompleted)
            {
                _sendSignal.WaitOne(50);

                byte[][] control;
                HandFramePayload? frame;
                lock (_sendLock)
                {
                    control = _controlMessages.ToArray();
                    _controlMessages.Clear();
                    frame = _pendingFrame;
                    _pendingFrame = null;
                }

                foreach (var message in control) WriteMessage(pipe, message);

                if (frame.HasValue)
                {
                    WriteMessage(pipe, StructSerializer.BuildMessage(MessageType.HandFrame, frame.Value));
                    FramesSent++;
                }

                if (DateTime.UtcNow - lastHeartbeat >= HeartbeatInterval)
                {
                    WriteMessage(pipe, StructSerializer.BuildMessage(MessageType.GloveState, new GloveStatePayload { GloveConnected = (byte)(_gloveConnected ? 1 : 0) }));
                    WriteMessage(pipe, StructSerializer.BuildEmptyMessage(MessageType.Heartbeat));
                    lastHeartbeat = DateTime.UtcNow;
                }
            }
        }
        finally
        {
            linkCancellation.Cancel();
            try
            {
                await readTask;
            }
            catch
            {
                // read loop errors just mean the link is gone
            }
        }
    }

    private static void WriteMessage(NamedPipeClientStream pipe, byte[] message)
    {
        pipe.Write(message, 0, message.Length);
    }

    private async Task ReadLoopAsync(NamedPipeClientStream pipe, TaskCompletionSource<bool> handshakeDone, CancellationToken token)
    {
        var buffer = new byte[HelperLinkProtocol.MaxMessageSize];
        try
        {
            while (!token.IsCancellationRequested && pipe.IsConnected)
            {
                int total = 0;
                do
                {
                    int read = await pipe.ReadAsync(buffer.AsMemory(total), token);
                    if (read == 0) return;
                    total += read;
                } while (!pipe.IsMessageComplete && total < buffer.Length);

                HandleMessage(buffer.AsSpan(0, total), handshakeDone);
            }
        }
        finally
        {
            handshakeDone.TrySetResult(false);
        }
    }

    private unsafe void HandleMessage(ReadOnlySpan<byte> message, TaskCompletionSource<bool> handshakeDone)
    {
        if (!StructSerializer.TryReadHeader(message, out var header)) return;

        switch ((MessageType)header.Type)
        {
            case MessageType.HelloAck when StructSerializer.TryReadPayload(message, out HelloAckPayload ack):
                DriverVersion = StructSerializer.ReadFixedString(ack.DriverVersion, 32);
                if (ack.Accepted == 0) SetState(DriverLinkState.Rejected);
                handshakeDone.TrySetResult(ack.Accepted != 0);
                break;

            case MessageType.DriverStatus when StructSerializer.TryReadPayload(message, out DriverStatusPayload status):
                LastStatus = status;
                LastStatusTime = DateTime.UtcNow;
                break;

            case MessageType.ForceFeedback when StructSerializer.TryReadPayload(message, out ForceFeedbackPayload forceFeedback):
                var values = new short[5];
                for (int i = 0; i < 5; i++) values[i] = forceFeedback.Values[i];
                ForceFeedbackReceived?.Invoke(values);
                break;

            case MessageType.Haptic when StructSerializer.TryReadPayload(message, out HapticPayload haptic):
                HapticReceived?.Invoke(haptic);
                break;
        }
    }
}
