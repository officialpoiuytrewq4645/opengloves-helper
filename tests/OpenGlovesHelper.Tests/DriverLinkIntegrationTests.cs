using System.Collections.Concurrent;
using System.Diagnostics;
using OpenGlovesHelper.Core;
using OpenGlovesHelper.Core.Connections;
using OpenGlovesHelper.Core.Driver;
using OpenGlovesHelper.Core.Session;
using OpenGlovesHelper.Core.Settings;

namespace OpenGlovesHelper.Tests;

/// <summary>
/// Runs the real driver-side pipe code (helper_link_harness.exe, built from the driver sources) against the
/// helper's HandSession with a simulated glove. Skipped if the harness hasn't been built.
/// </summary>
public class DriverLinkIntegrationTests
{
    private static readonly string HarnessPath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, @"..\..\..\..\..\..\opengloves-driver\builds\harness\helper_link_harness.exe"));

    [Fact]
    public void SimulatedGloveStreamsThroughRealDriverPipe()
    {
        if (!File.Exists(HarnessPath))
        {
            Assert.Fail($"harness not built: {HarnessPath} (run opengloves-driver\\driver\\tests\\build_harness.bat)");
        }

        var output = new ConcurrentQueue<string>();
        using var harness = Process.Start(new ProcessStartInfo(HarnessPath, "8 right")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        harness.OutputDataReceived += (_, args) =>
        {
            if (args.Data != null) output.Enqueue(args.Data);
        };
        harness.BeginOutputReadLine();

        var settings = new HandSettings { Connection = ConnectionType.Simulated, ForceFeedbackEnabled = true };
        using (var session = new HandSession(HandSide.Right, settings, "test"))
        {
            session.Start(legacyPipesEnabled: false);

            Assert.True(WaitFor(() => session.DriverLink.State == DriverLinkState.Connected, 5000), "driver link never connected");
            Assert.True(WaitFor(() => output.Contains("LIVE 1"), 3000), "driver never saw the hand go live");
            Assert.True(WaitFor(() => output.Any(line => line.StartsWith("FRAME")), 3000), "no frames reached the driver");
            Assert.True(WaitFor(() => session.DriverLink.LastStatus != null, 2000), "no driver status received");
            Assert.Equal(3, session.DriverLink.LastStatus!.Value.TrackingReferenceIndex);

            // force feedback from the driver is forwarded to the glove in the firmware's format
            var simulated = (SimulatedGloveConnection)session.Connection!;
            Assert.True(WaitFor(() => simulated.LastWritten?.StartsWith("A100B200C300D400E500") == true, 4000), $"FFB not forwarded, last write: {simulated.LastWritten}");
            Assert.True(WaitFor(() => session.LastHaptic != null, 2000), "haptic not received");

            session.DriverLink.RequestSettingsReload();
            Assert.True(WaitFor(() => output.Contains("RELOAD"), 2000), "reload not delivered");

            // glove goes away -> driver marks the hand not live
            session.ApplyConnectionSettings(new HandSettings { Connection = ConnectionType.None });
            Assert.True(WaitFor(() => output.Contains("LIVE 0"), 2000), "driver didn't see the glove disconnect");
        }

        harness.WaitForExit(10000);
        Assert.Contains(output, line => line.Contains("hello from helper test (protocol 1) - accepted"));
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
