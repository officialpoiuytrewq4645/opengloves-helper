using System.IO.Pipes;

namespace OpenGlovesHelper.Core.Compat;

/// <summary>
/// Hosts the original force feedback pipe (\\.\pipe\vrapplication\ffb\curl\left|right) that games / the FFB demo
/// write 5 shorts (thumb..pinky, 0..1000) into. The original driver hosted this; the helper does now.
/// </summary>
public sealed class ForceFeedbackPipeServer : IDisposable
{
    private const int MessageSize = 10;

    private readonly HandSide _hand;
    private CancellationTokenSource? _cancellation;
    private Task? _task;

    public ForceFeedbackPipeServer(HandSide hand)
    {
        _hand = hand;
    }

    public static string PipeName(HandSide hand) => $@"vrapplication\ffb\curl\{hand.ToPipeName()}";

    public bool ClientConnected { get; private set; }
    public string? LastError { get; private set; }

    public event Action<short[]>? ForceFeedbackReceived;

    public void Start()
    {
        if (_task != null) return;
        _cancellation = new CancellationTokenSource();
        _task = Task.Run(() => ServeAsync(_cancellation.Token));
    }

    public void Stop()
    {
        _cancellation?.Cancel();
        try
        {
            _task?.Wait(2000);
        }
        catch (AggregateException)
        {
        }

        _task = null;
        _cancellation?.Dispose();
        _cancellation = null;
        ClientConnected = false;
    }

    public void Dispose() => Stop();

    private async Task ServeAsync(CancellationToken token)
    {
        var buffer = new byte[MessageSize];
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = new NamedPipeServerStream(PipeName(_hand), PipeDirection.In, 1, PipeTransmissionMode.Message, PipeOptions.Asynchronous, MessageSize, MessageSize);
                LastError = null;
            }
            catch (IOException exception)
            {
                LastError = exception.Message;
                await Task.Delay(5000, token).ContinueWith(_ => { });
                continue;
            }

            await using (pipe)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(token);
                    ClientConnected = true;

                    while (!token.IsCancellationRequested && pipe.IsConnected)
                    {
                        int total = 0;
                        while (total < MessageSize)
                        {
                            int read = await pipe.ReadAsync(buffer.AsMemory(total), token);
                            if (read == 0) break;
                            total += read;
                        }

                        if (total < MessageSize) break;

                        var values = new short[5];
                        for (int i = 0; i < 5; i++) values[i] = BitConverter.ToInt16(buffer, i * 2);
                        ForceFeedbackReceived?.Invoke(values);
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
                    ClientConnected = false;
                }
            }
        }
    }
}
