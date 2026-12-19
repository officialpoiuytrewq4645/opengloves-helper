using System.IO.Pipes;
using System.Runtime.InteropServices;
using OpenGlovesHelper.Core.Connections;
using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Protocol;

namespace OpenGlovesHelper.Core.Compat;

// Layouts of the original driver's input pipe structs (NamedPipeInputDataVersion v1 / v2).
[StructLayout(LayoutKind.Sequential)]
public unsafe struct LegacyInputV1
{
    public fixed float Flexion[20];
    public fixed float Splay[5];
    public float JoyX;
    public float JoyY;
    [MarshalAs(UnmanagedType.U1)] public bool JoyButton;
    [MarshalAs(UnmanagedType.U1)] public bool TriggerButton;
    [MarshalAs(UnmanagedType.U1)] public bool AButton;
    [MarshalAs(UnmanagedType.U1)] public bool BButton;
    [MarshalAs(UnmanagedType.U1)] public bool Grab;
    [MarshalAs(UnmanagedType.U1)] public bool Pinch;
    [MarshalAs(UnmanagedType.U1)] public bool Menu;
    [MarshalAs(UnmanagedType.U1)] public bool Calibrate;
}

[StructLayout(LayoutKind.Sequential)]
public struct LegacyInputV2
{
    public LegacyInputV1 Base;
    public float TriggerValue;
}

/// <summary>
/// Hosts the original driver's input pipes (\\.\pipe\vrapplication\input\glove\v1|v2\left|right) so apps that fed
/// the old driver (e.g. GloveBridge) keep working. Received data is exposed as a glove connection.
/// </summary>
public sealed class LegacyInputPipeConnection : GloveConnectionBase
{
    public const int V1Size = 116;
    public const int V2Size = 120;

    private readonly HandSide _hand;
    private CancellationTokenSource? _cancellation;
    private readonly List<Task> _tasks = [];
    private int _connectedClients;

    public LegacyInputPipeConnection(HandSide hand)
    {
        _hand = hand;
    }

    public override ConnectionType Type => ConnectionType.ExternalPipe;
    public override string Description => $"Legacy input pipe (vrapplication\\input\\glove\\v1|v2\\{_hand.ToPipeName()})";

    public static string PipeName(int version, HandSide hand) => $@"vrapplication\input\glove\v{version}\{hand.ToPipeName()}";

    public override void Start()
    {
        if (_cancellation != null) return;
        _cancellation = new CancellationTokenSource();
        SetState(ConnectionState.Searching);
        _tasks.Add(Task.Run(() => ServeAsync(1, V1Size, _cancellation.Token)));
        _tasks.Add(Task.Run(() => ServeAsync(2, V2Size, _cancellation.Token)));
    }

    public override void Stop()
    {
        _cancellation?.Cancel();
        try
        {
            Task.WaitAll(_tasks.ToArray(), 2000);
        }
        catch (AggregateException)
        {
        }

        _tasks.Clear();
        _cancellation?.Dispose();
        _cancellation = null;
        SetState(ConnectionState.Stopped);
    }

    public override bool Write(string data) => false;

    private async Task ServeAsync(int version, int size, CancellationToken token)
    {
        var buffer = new byte[size];
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = new NamedPipeServerStream(PipeName(version, _hand), PipeDirection.In, 1, PipeTransmissionMode.Message, PipeOptions.Asynchronous, size, size);
            }
            catch (IOException exception)
            {
                // someone else (e.g. an old driver build) already owns the pipe name
                SetState(ConnectionState.Error, $"v{version} pipe unavailable: {exception.Message}");
                await Task.Delay(5000, token).ContinueWith(_ => { });
                continue;
            }

            await using (pipe)
            {
                bool counted = false;
                try
                {
                    await pipe.WaitForConnectionAsync(token);
                    counted = true;
                    if (Interlocked.Increment(ref _connectedClients) == 1) SetState(ConnectionState.Connected);

                    while (!token.IsCancellationRequested && pipe.IsConnected)
                    {
                        int read = await ReadMessageAsync(pipe, buffer, token);
                        if (read == 0) break;
                        if (read == size) RaiseFrame(Decode(buffer, version));
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (IOException)
                {
                    // client went away
                }
                finally
                {
                    if (counted && Interlocked.Decrement(ref _connectedClients) <= 0)
                    {
                        Interlocked.Exchange(ref _connectedClients, 0);
                        if (!token.IsCancellationRequested) SetState(ConnectionState.Searching);
                    }
                }
            }
        }
    }

    private static async Task<int> ReadMessageAsync(NamedPipeServerStream pipe, byte[] buffer, CancellationToken token)
    {
        int total = 0;
        do
        {
            int read = await pipe.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token);
            if (read == 0) return total;
            total += read;
        } while (!pipe.IsMessageComplete && total < buffer.Length);

        // oversized message: drain the rest so the next read is aligned
        var scratch = new byte[256];
        while (!pipe.IsMessageComplete)
        {
            if (await pipe.ReadAsync(scratch, token) == 0) break;
            total = -1;
        }

        return total;
    }

    public static unsafe GloveFrame Decode(ReadOnlySpan<byte> data, int version)
    {
        var v1 = MemoryMarshal.Read<LegacyInputV1>(data);
        var frame = new GloveFrame { HasJointData = true };

        for (int i = 0; i < 20; i++) frame.Joints[i] = v1.Flexion[i];
        for (int finger = 0; finger < 5; finger++)
        {
            float sum = 0;
            for (int joint = 0; joint < 4; joint++) sum += v1.Flexion[finger * 4 + joint];
            frame.Curl[finger] = sum / 4f;

            // -2 is the old protocol's "no splay data"
            frame.Splay[finger] = v1.Splay[finger] < -1.5f ? 0f : v1.Splay[finger];
            if (v1.Splay[finger] >= -1.5f) frame.HasSplay = true;
        }

        frame.JoystickX = v1.JoyX;
        frame.JoystickY = v1.JoyY;

        if (v1.JoyButton) frame.Buttons |= GloveButtons.JoystickClick;
        if (v1.TriggerButton) frame.Buttons |= GloveButtons.TriggerClick;
        if (v1.AButton) frame.Buttons |= GloveButtons.AClick;
        if (v1.BButton) frame.Buttons |= GloveButtons.BClick;
        if (v1.Grab) frame.Buttons |= GloveButtons.Grab;
        if (v1.Pinch) frame.Buttons |= GloveButtons.Pinch;
        if (v1.Menu) frame.Buttons |= GloveButtons.Menu;
        if (v1.Calibrate) frame.Buttons |= GloveButtons.Calibrate;

        frame.Trigger = version >= 2 ? MemoryMarshal.Read<LegacyInputV2>(data).TriggerValue : (v1.TriggerButton ? 1f : 0f);
        return frame;
    }
}
