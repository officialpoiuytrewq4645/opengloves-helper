using System.IO.Pipes;
using System.Runtime.InteropServices;
using OpenGlovesHelper.Core;
using OpenGlovesHelper.Core.Compat;
using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Protocol;

namespace OpenGlovesHelper.Tests;

/// <summary>The helper hosts the original driver's pipes; old clients (GloveBridge, games) must still work.</summary>
public class LegacyPipeTests
{
    [Fact]
    public unsafe void GloveBridgeStyleClientFeedsTheHelper()
    {
        using var connection = new LegacyInputPipeConnection(HandSide.Left);
        var received = new TaskCompletionSource<GloveFrame>();
        connection.FrameReceived += frame => received.TrySetResult(frame);
        connection.Start();

        // same as GloveBridge: open the v1 pipe for writing and write the raw struct
        using var client = new NamedPipeClientStream(".", LegacyInputPipeConnection.PipeName(1, HandSide.Left), PipeDirection.Out);
        client.Connect(3000);

        var data = new LegacyInputV1 { JoyX = 0.5f, Grab = true };
        for (int joint = 0; joint < 4; joint++) data.Flexion[2 * 4 + joint] = 0.8f;
        for (int finger = 0; finger < 5; finger++) data.Splay[finger] = -2f;
        var bytes = new byte[LegacyInputPipeConnection.V1Size];
        MemoryMarshal.Write(bytes, in data);
        client.Write(bytes);
        client.Flush();

        Assert.True(received.Task.Wait(3000), "no frame received");
        var frame = received.Task.Result;
        Assert.Equal(0.8f, frame.Curl[2], 3);
        Assert.Equal(0.5f, frame.JoystickX, 3);
        Assert.True(frame.Buttons.HasFlag(GloveButtons.Grab));
        Assert.False(frame.HasSplay);
    }

    [Fact]
    public void GameForceFeedbackIsReceived()
    {
        using var server = new ForceFeedbackPipeServer(HandSide.Right);
        var received = new TaskCompletionSource<short[]>();
        server.ForceFeedbackReceived += values => received.TrySetResult(values);
        server.Start();

        using var client = new NamedPipeClientStream(".", ForceFeedbackPipeServer.PipeName(HandSide.Right), PipeDirection.Out);
        client.Connect(3000);
        var bytes = new byte[10];
        short[] values = [1000, 750, 500, 250, 0];
        for (int i = 0; i < 5; i++) BitConverter.GetBytes(values[i]).CopyTo(bytes, i * 2);
        client.Write(bytes);
        client.Flush();

        Assert.True(received.Task.Wait(3000), "no force feedback received");
        Assert.Equal(values, received.Task.Result);
    }
}
