using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenGlovesHelper.Core;
using OpenGlovesHelper.Core.Connections;
using OpenGlovesHelper.Core.Encoding;
using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Processing;
using OpenGlovesHelper.Core.Protocol;
using OpenGlovesHelper.Core.Session;
using OpenGlovesHelper.Core.Settings;
using Xunit;

namespace OpenGlovesHelper.Tests;

public class RawModeTests
{
    private static RawSensorSettings LearnedSettings()
    {
        RawSensorSettings rawSensorSettings = new RawSensorSettings
        {
            MedianWindow = 1,
            LockSensorRange = true
        };
        Array.Fill(rawSensorSettings.SinMin, 615);
        Array.Fill(rawSensorSettings.SinMax, 3481);
        Array.Fill(rawSensorSettings.CosMin, 615);
        Array.Fill(rawSensorSettings.CosMax, 3481);
        return rawSensorSettings;
    }

    private static GloveFrame RawFrame(double curlTurns)
    {
        GloveFrame gloveFrame = new GloveFrame();
        for (int i = 0; i < 5; i++)
        {
            gloveFrame.Curl[i] = (float)(curlTurns / 3.0);
        }
        Assert.True(AlphaEncoding.TryDecode(SimulatedGloveConnection.BuildRawLine(gloveFrame, 4095), 4095, out GloveFrame frame));
        return frame;
    }

    [Fact]
    public void TracksMultipleTurnsForwardAndBack()
    {
        RawSensorMixer rawSensorMixer = new RawSensorMixer();
        RawSensorSettings settings = LearnedSettings();
        IEnumerable<double> enumerable = (from step in Enumerable.Range(0, 281)
            select (double)step / 100.0).Concat(from step in Enumerable.Range(0, 251)
            select 2.8 - (double)step / 100.0);
        foreach (double item in enumerable)
        {
            GloveFrame gloveFrame = RawFrame(item);
            Assert.True(rawSensorMixer.Apply(gloveFrame, settings, 4095));
            Assert.True(gloveFrame.IsRawSensorFrame);
            Assert.Equal(item, (double)gloveFrame.Curl[2], 2);
        }
    }

    [Fact]
    public void FirmwareTurnCountSurvivesFastMovement()
    {
        RawSensorMixer rawSensorMixer = new RawSensorMixer();
        RawSensorMixer rawSensorMixer2 = new RawSensorMixer();
        RawSensorSettings settings = LearnedSettings();
        double num = 0.0;
        for (int i = 0; i <= 6; i++)
        {
            double num2 = (double)i * 0.6;
            GloveFrame gloveFrame = RawFrame(num2);
            gloveFrame.RawValues["(BU)"] = (int)(num2 * 100.0);
            rawSensorMixer.Apply(gloveFrame, settings, 4095);
            Assert.Equal(num2, (double)gloveFrame.Curl[1], 2);
            GloveFrame gloveFrame2 = RawFrame(num2);
            rawSensorMixer2.Apply(gloveFrame2, settings, 4095);
            num = gloveFrame2.Curl[1];
        }
        Assert.NotEqual(3.6, num, 1);
    }

    [Fact]
    public void ResetRotationRezeroesTheTurnCount()
    {
        RawSensorMixer rawSensorMixer = new RawSensorMixer();
        RawSensorSettings settings = LearnedSettings();
        for (int i = 0; i <= 150; i++)
        {
            rawSensorMixer.Apply(RawFrame((double)i / 100.0), settings, 4095);
        }
        rawSensorMixer.ResetRotation();
        GloveFrame gloveFrame = RawFrame(1.6);
        rawSensorMixer.Apply(gloveFrame, settings, 4095);
        Assert.Equal(-0.4, (double)gloveFrame.Curl[0], 2);
    }

    [Fact]
    public void LearnsSensorRangeAndDecodesSplay()
    {
        RawSensorMixer rawSensorMixer = new RawSensorMixer();
        RawSensorSettings rawSensorSettings = new RawSensorSettings
        {
            MedianWindow = 1
        };
        GloveFrame gloveFrame = null;
        for (int i = 0; i <= 300; i++)
        {
            gloveFrame = RawFrame((double)i / 100.0);
            rawSensorMixer.Apply(gloveFrame, rawSensorSettings, 4095);
        }
        Assert.InRange<int>(rawSensorSettings.SinMax[1] - rawSensorSettings.SinMin[1], 2800, 2900);
        Assert.True(gloveFrame.HasSplay);
    }

    [Fact]
    public void EllipseFitFindsCentreFromPartialTurn()
    {
        List<(double, double)> list = new List<(double, double)>();
        Random random = new Random(3);
        for (int i = 0; i < 600; i++)
        {
            double num = -0.4 + 4.39822971502571 * (double)(i % 300) / 300.0;
            list.Add((2600.0 + 300.0 * Math.Sin(num) + random.NextDouble() * 8.0, 2500.0 + 350.0 * Math.Cos(num) + random.NextDouble() * 8.0));
        }
        SensorEllipseFit.Result result = SensorEllipseFit.Fit(list);
        Assert.NotNull((object)result);
        Assert.InRange<double>(result.SinCenter, 2590.0, 2615.0);
        Assert.InRange<double>(result.CosCenter, 2490.0, 2515.0);
        Assert.InRange<double>(result.SinRadius, 290.0, 310.0);
        Assert.InRange<double>(result.CosRadius, 340.0, 360.0);
        double num2 = (list.Min<(double, double)>(((double Sin, double Cos) sample) => sample.Sin) + list.Max<(double, double)>(((double Sin, double Cos) sample) => sample.Sin)) / 2.0;
        Assert.True(Math.Abs(num2 - 2600.0) > 25.0, "min/max should be fooled by the partial turn");
    }

    [Fact]
    public void FitSensorRangesWritesAndLocksSettings()
    {
        RawSensorMixer rawSensorMixer = new RawSensorMixer();
        RawSensorSettings rawSensorSettings = new RawSensorSettings
        {
            MedianWindow = 1
        };
        for (int i = 0; i <= 300; i++)
        {
            rawSensorMixer.Apply(RawFrame((double)i / 100.0 * 0.25), rawSensorSettings, 4095);
        }
        string[] array = rawSensorMixer.FitSensorRanges(rawSensorSettings);
        Assert.True(rawSensorSettings.LockSensorRange);
        Assert.DoesNotContain("not enough", array[1]);
        Assert.InRange<double>((double)(rawSensorSettings.CosMin[1] + rawSensorSettings.CosMax[1]) / 2.0, 2030.0, 2070.0);
    }

    [Fact]
    public void PartialTurnFingerSurvivesGlitchWithoutTurnCounting()
    {
        RawSensorMixer mixer = new RawSensorMixer();
        RawSensorSettings settings = new RawSensorSettings
        {
            MedianWindow = 1
        };
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j <= 200; j++)
            {
                mixer.Apply(Frame((double)j / 200.0), settings, 4095);
            }
        }
        string[] array = mixer.FitSensorRanges(settings);
        Assert.True(array[1].Contains("no turn counting"), array[1]);
        float num = Read(Frame(0.0));
        for (int k = 1; k <= 100; k++)
        {
            float num2 = Read(Frame((double)k / 100.0));
            Assert.True(num2 > num - 0.005f, $"went backwards at {k}%");
            num = num2;
        }
        float num3 = num;
        for (int num4 = 99; num4 >= 0; num4--)
        {
            num = Read(Frame((double)num4 / 100.0));
        }
        Assert.InRange<float>(num3 - num, 0.7f, 0.8f);
        float num5 = Read(Frame(0.5));
        Read(Frame(0.5, 300, 300));
        Assert.Equal(num5, Read(Frame(0.5)), 3);
        static GloveFrame Frame(double fraction, int sinBump = 0, int cosBump = 0)
        {
            double num6 = 2.0 + fraction * 0.75 * 2.0 * Math.PI;
            GloveFrame gloveFrame = new GloveFrame();
            gloveFrame.RawValues["(BS)"] = (int)(2500.0 + 330.0 * Math.Sin(num6)) + sinBump;
            gloveFrame.RawValues["(BC)"] = (int)(2530.0 + 280.0 * Math.Cos(num6)) + cosBump;
            gloveFrame.RawValues["(BU)"] = 0;
            return gloveFrame;
        }
        float Read(GloveFrame frame)
        {
            mixer.Apply(frame, settings, 4095);
            return frame.Curl[1];
        }
    }

    [Theory]
    [InlineData(new object[] { 1 })]
    [InlineData(new object[] { -1 })]
    public void OpenAndClosedEndpointsPlaceTheGapEvenWithStrayPoints(int direction)
    {
        RawSensorMixer rawSensorMixer = new RawSensorMixer();
        RawSensorSettings rawSensorSettings = new RawSensorSettings
        {
            MedianWindow = 1
        };
        for (int i = 0; i < 6; i++)
        {
            for (int j = 0; j < 40; j++)
            {
                rawSensorMixer.Apply(At(Pose(0.0)), rawSensorSettings, 4095);
            }
            for (int k = 1; k < 6; k++)
            {
                rawSensorMixer.Apply(At(Pose((double)k / 6.0)), rawSensorSettings, 4095);
            }
            for (int l = 0; l < 40; l++)
            {
                rawSensorMixer.Apply(At(Pose(1.0)), rawSensorSettings, 4095);
            }
            for (int num = 5; num > 0; num--)
            {
                rawSensorMixer.Apply(At(Pose((double)num / 6.0)), rawSensorSettings, 4095);
            }
        }
        double num2 = -2.6 - (double)direction * 0.5026548245743667 / 2.0;
        for (int m = -2; m <= 2; m++)
        {
            rawSensorMixer.Apply(At(num2 + (double)m * 0.08), rawSensorSettings, 4095);
        }
        for (int n = 0; n < 300; n++)
        {
            rawSensorMixer.Apply(At(Pose((double)n / 300.0)), rawSensorSettings, 4095);
        }
        rawSensorMixer.FitSensorRanges(rawSensorSettings);
        rawSensorSettings.OpenAngle[0] = Pose(0.0);
        rawSensorSettings.ClosedAngle[0] = Pose(1.0);
        (float, float)? tuple = rawSensorMixer.ApplyEndpoints(0, rawSensorSettings);
        Assert.NotNull<(float, float)>(tuple);
        Assert.InRange<float>(Math.Abs(tuple.Value.Item2 - tuple.Value.Item1), 0.88f, 0.96f);
        float num3 = float.NaN;
        for (int num4 = 0; num4 <= 100; num4++)
        {
            GloveFrame gloveFrame = At(Pose((double)num4 / 100.0));
            rawSensorMixer.Apply(gloveFrame, rawSensorSettings, 4095);
            if (!float.IsNaN(num3))
            {
                Assert.True(Math.Abs(gloveFrame.Curl[0] - num3) < 0.05f, $"jumped at {num4}%");
            }
            num3 = gloveFrame.Curl[0];
        }
        static GloveFrame At(double angle)
        {
            GloveFrame gloveFrame2 = new GloveFrame();
            gloveFrame2.RawValues["(AS)"] = (int)(2600.0 + 500.0 * Math.Sin(angle));
            gloveFrame2.RawValues["(AC)"] = (int)(2650.0 + 400.0 * Math.Cos(angle));
            return gloveFrame2;
        }
        double Pose(double fraction)
        {
            return -2.6 + (double)direction * fraction * 5.7805304826052195;
        }
    }

    [Fact]
    public void CapturedTravelPlacesGapAndSetPointsOnlyPickEnds()
    {
        List<double> capturedAngles = (from i in Enumerable.Range(0, 200)
            select 2.6 + (double)i / 199.0 * 0.75 * 2.0 * Math.PI into a
            select Math.Atan2(Math.Sin(a), Math.Cos(a))).ToList();
        RawSensorSettings rawSensorSettings = new RawSensorSettings();
        rawSensorSettings.OpenAngle[0] = 1.0;
        (float, float)? tuple = RawSensorMixer.ApplyCapturedTravel(0, rawSensorSettings, capturedAngles);
        Assert.NotNull<(float, float)>(tuple);
        Assert.InRange<float>(tuple.Value.Item2 - tuple.Value.Item1, 0.73f, 0.76f);
        Assert.Null<double>(rawSensorSettings.OpenAngle[0]);
        double num = 4.956194490192345;
        double num2 = Math.Abs(Math.Atan2(Math.Sin(rawSensorSettings.WrapAngle[0].Value - num), Math.Cos(rawSensorSettings.WrapAngle[0].Value - num)));
        Assert.InRange<double>(num2, 3.041592653589793, Math.PI);
    }

    [Fact]
    public void NearlyFullTurnFingerCountsTurnsInstead()
    {
        List<double> capturedAngles = (from i in Enumerable.Range(0, 300)
            select -2.6 + (double)i / 299.0 * 0.96 * 2.0 * Math.PI into a
            select Math.Atan2(Math.Sin(a), Math.Cos(a))).ToList();
        RawSensorSettings rawSensorSettings = new RawSensorSettings();
        rawSensorSettings.WrapAngle[0] = 1.0;
        Assert.Null<(float, float)>(RawSensorMixer.ApplyCapturedTravel(0, rawSensorSettings, capturedAngles));
        Assert.Null<double>(rawSensorSettings.WrapAngle[0]);
    }

    [Fact]
    public void NonRawPacketsAreLeftAlone()
    {
        Assert.True(AlphaEncoding.TryDecode("A100B200C300D400E500", 4095, out GloveFrame frame));
        Assert.False(new RawSensorMixer().Apply(frame, new RawSensorSettings(), 4095));
        Assert.False(frame.IsRawSensorFrame);
    }

    [Fact]
    public void RawGesturesAreDerivedFromCurl()
    {
        GloveFrame gloveFrame = RawFrame(0.0);
        gloveFrame.IsRawSensorFrame = true;
        for (int i = 0; i < 5; i++)
        {
            gloveFrame.Curl[i] = 0.9f;
        }
        GloveFrame gloveFrame2 = new SignalProcessor().Process(gloveFrame, new HandSettings());
        Assert.True(gloveFrame2.Buttons.HasFlag(GloveButtons.Grab));
        Assert.True(gloveFrame2.Buttons.HasFlag(GloveButtons.Pinch));
        Assert.True(gloveFrame2.Buttons.HasFlag(GloveButtons.TriggerClick));
        Assert.Equal(0.8f, gloveFrame2.Trigger, 3);
    }

    [Fact]
    public void SplayCentreScalesEachSideSeparately()
    {
        HandSettings settings = new HandSettings();
        settings.Splay[1].Min = -0.2f;
        settings.Splay[1].Max = 0.6f;
        settings.Splay[1].Center = 0.1f; // 0.3 of travel to the left, 0.5 to the right
        Assert.Equal(0f, Output(0.1f), 3);
        Assert.Equal(-1f, Output(-0.2f), 3);
        Assert.Equal(1f, Output(0.6f), 3);
        Assert.Equal(-0.5f, Output(-0.05f), 3);
        Assert.Equal(0.5f, Output(0.35f), 3);
        float Output(float raw)
        {
            GloveFrame gloveFrame = new GloveFrame
            {
                HasSplay = true,
                TimestampTicks = DateTime.UtcNow.Ticks
            };
            gloveFrame.Splay[1] = raw;
            return new SignalProcessor().Process(gloveFrame, settings).Splay[1];
        }
    }

    [Fact]
    public void SplayCaptureAndCentreFromSimulatedGlove()
    {
        HandSettings handSettings = new HandSettings
        {
            Connection = ConnectionType.Simulated
        };
        HandSession session = new HandSession(HandSide.Right, handSettings, "test");
        try
        {
            session.Start(legacyPipesEnabled: false);
            Assert.True(WaitFor(() => session.History.Latest.HasValue, 3000));
            session.StartSplayCapture();
            Thread.Sleep(2500); // simulator wags splay ±0.3
            Assert.Equal<int>(5, session.FinishSplayCapture());
            Assert.InRange<float>(handSettings.Splay[0].Max - handSettings.Splay[0].Min, 0.2f, 0.7f);
            Assert.True(session.SetSplayCenter());
            Assert.NotNull<float>(handSettings.Splay[0].Center);
        }
        finally
        {
            if (session != null)
            {
                ((IDisposable)session).Dispose();
            }
        }
    }

    [Fact]
    public void CalibrationCommandsDescribeEachFinger()
    {
        HandSettings handSettings = new HandSettings();
        RawSensorSettings raw = handSettings.Raw;
        for (int i = 0; i < 5; i++)
        {
            ref int reference = ref raw.SinMin[i];
            ref int reference2 = ref raw.SinMax[i];
            ref int reference3 = ref raw.CosMin[i];
            ref int reference4 = ref raw.CosMax[i];
            reference = 2000;
            reference2 = 3000;
            reference3 = 2100;
            reference4 = 3100;
        }
        raw.WrapAngle[1] = 1.25;
        handSettings.Curl[1].Min = 0.2f;
        handSettings.Curl[1].Max = 0.85f;
        handSettings.Curl[0].Min = -0.1f;
        handSettings.Curl[0].Max = 0.9f;
        handSettings.Curl[0].Invert = true;
        handSettings.Splay[1].Min = -0.5f;
        handSettings.Splay[1].Max = 0.5f;
        handSettings.Splay[1].Center = 0.1f;
        using HandSession handSession = new HandSession(HandSide.Left, handSettings, "test");
        List<string> list = handSession.BuildGloveCalibrationCommands();
        Assert.Contains<string>("ZCircle 1 2000 3000 2100 3100", (IEnumerable<string>)list);
        Assert.Contains<string>("ZCurl 1 1 1250 200 850", (IEnumerable<string>)list);
        Assert.Contains<string>("ZCurl 0 2 0 900 -100", (IEnumerable<string>)list);
        Assert.Contains<string>("ZSplay 1 1024 3071 2252", (IEnumerable<string>)list);
        Assert.Equal("ZSaveCal", list[list.Count - 2]);
    }

    [Fact]
    public void GloveModeWithAppCalibrationPassesValuesThrough()
    {
        HandSettings handSettings = new HandSettings
        {
            GloveHasAppCalibration = true
        };
        handSettings.Curl[2].Min = 0.3f;
        handSettings.Curl[2].Max = 0.6f;
        GloveFrame gloveFrame = new GloveFrame
        {
            TimestampTicks = DateTime.UtcNow.Ticks
        };
        gloveFrame.Curl[2] = 0.75f;
        gloveFrame.FillJointsFromCurl();
        Assert.Equal(0.75f, new SignalProcessor().Process(gloveFrame, handSettings).Curl[2], 3);
        handSettings.GloveHasAppCalibration = false;
        Assert.Equal(1f, new SignalProcessor().Process(gloveFrame, handSettings).Curl[2], 3);
    }

    [Fact]
    public void GloveModeStillHonoursLaterInvertAndEndpointEdits()
    {
        HandSettings settings = new HandSettings
        {
            GloveHasAppCalibration = true
        };
        settings.Curl[2].Min = 0.2f;
        settings.Curl[2].Max = 0.8f;
        settings.GloveCurlOpen[2] = 0.2f;
        settings.GloveCurlClosed[2] = 0.8f;
        Assert.Equal(0.25f, Output(0.25f), 3);
        settings.Curl[2].Invert = true;
        Assert.Equal(0.75f, Output(0.25f), 3);
        settings.Curl[2].Invert = false;
        ChannelSettings channelSettings = settings.Curl[2];
        ChannelSettings obj = settings.Curl[2];
        float min = 0.8f;
        float max = 0.2f;
        channelSettings.Min = min;
        obj.Max = max;
        Assert.Equal(0.75f, Output(0.25f), 3);
        float Output(float gloveValue)
        {
            GloveFrame gloveFrame = new GloveFrame
            {
                TimestampTicks = DateTime.UtcNow.Ticks
            };
            gloveFrame.Curl[2] = gloveValue;
            gloveFrame.FillJointsFromCurl();
            SignalProcessor.UndoGloveCurlRange(gloveFrame, settings);
            return new SignalProcessor().Process(gloveFrame, settings).Curl[2];
        }
    }

    [Fact]
    public void SplayReadsTheSameInGloveModeAsInRawMode()
    {
        HandSettings handSettings = new HandSettings();
        handSettings.Splay[4].Min = -0.4f;
        handSettings.Splay[4].Max = 0.6f;
        handSettings.Splay[4].Center = 0.1f;
        handSettings.Splay[4].Invert = true;
        handSettings.GloveSplayMin[4] = -0.4f;
        handSettings.GloveSplayMax[4] = 0.6f;
        handSettings.GloveSplayCenter[4] = 0.1f;
        float[] array = new float[5] { -0.4f, -0.1f, 0.1f, 0.35f, 0.6f };
        foreach (float num in array)
        {
            GloveFrame gloveFrame = new GloveFrame
            {
                HasSplay = true,
                IsRawSensorFrame = true,
                TimestampTicks = DateTime.UtcNow.Ticks
            };
            gloveFrame.Splay[4] = num;
            handSettings.GloveHasAppCalibration = false;
            float num2 = new SignalProcessor().Process(gloveFrame, handSettings).Splay[4];
            float num3 = ((num >= 0.1f) ? ((num - 0.1f) / 0.5f) : ((num - 0.1f) / 0.5f));
            GloveFrame gloveFrame2 = new GloveFrame
            {
                HasSplay = true,
                TimestampTicks = DateTime.UtcNow.Ticks
            };
            gloveFrame2.Splay[4] = num3;
            handSettings.GloveHasAppCalibration = true;
            SignalProcessor.UndoGloveCurlRange(gloveFrame2, handSettings);
            float num4 = new SignalProcessor().Process(gloveFrame2, handSettings).Splay[4];
            Assert.Equal(num2, num4, 3);
        }
    }

    [Fact]
    public void RemovingSetPositionsGoesBackToTheCapturedRange()
    {
        HandSettings handSettings = new HandSettings();
        using HandSession handSession = new HandSession(HandSide.Left, handSettings, "test");
        handSettings.CurlFullMin[1] = 0.1f;
        handSettings.CurlFullMax[1] = 0.9f;
        ChannelSettings channelSettings = handSettings.Curl[1];
        ChannelSettings obj = handSettings.Curl[1];
        float min = 0.3f;
        float max = 0.7f;
        channelSettings.Min = min;
        obj.Max = max;
        handSettings.Raw.OpenAngle[1] = 1.0;
        handSession.ClearCurlEndpoints();
        Assert.Equal<(float, float)>((0.1f, 0.9f), (handSettings.Curl[1].Min, handSettings.Curl[1].Max));
        Assert.Null<double>(handSettings.Raw.OpenAngle[1]);
        channelSettings = handSettings.Curl[1];
        ChannelSettings obj2 = handSettings.Curl[1];
        max = 0.7f;
        min = 0.3f;
        channelSettings.Min = max;
        obj2.Max = min;
        handSession.ClearCurlEndpoints();
        Assert.Equal<(float, float)>((0.9f, 0.1f), (handSettings.Curl[1].Min, handSettings.Curl[1].Max));
    }

    [Fact]
    public async Task ApplyingCalibrationSendsItAndSwitchesToGloveMode()
    {
        HandSettings settings = new HandSettings
        {
            Connection = ConnectionType.Simulated
        };
        settings.Raw.Enabled = true;
        for (int finger2 = 0; finger2 < 5; finger2++)
        {
            settings.Raw.SinMin[finger2] = 2000;
            settings.Raw.SinMax[finger2] = 3000;
            settings.Raw.CosMin[finger2] = 2100;
            settings.Raw.CosMax[finger2] = 3100;
        }
        HandSession session = new HandSession(HandSide.Left, settings, "test");
        try
        {
            session.Start(legacyPipesEnabled: false);
            SimulatedGloveConnection glove = (SimulatedGloveConnection)session.Connection;
            Assert.True(WaitFor(() => session.RawModeActive, 5000));
            Assert.True(await session.ApplyCalibrationToGloveAsync());
            Assert.True(settings.GloveHasAppCalibration);
            Assert.False(settings.Raw.Enabled);
            Assert.All<int>(Enumerable.Range(0, 5), (Action<int>)delegate(int finger)
            {
                Assert.NotNull<float>(settings.GloveCurlOpen[finger]);
            });
            Assert.Equal<int>(5, glove.Circles.Count);
            Assert.Contains<string>((IEnumerable<string>)glove.CalibrationCommands, (Predicate<string>)((string command) => command.StartsWith("SaveCal", StringComparison.OrdinalIgnoreCase)));
            Assert.True(WaitFor(() => !session.RawModeActive, 5000), "glove should leave raw mode");
        }
        finally
        {
            if (session != null)
            {
                ((IDisposable)session).Dispose();
            }
        }
    }

    [Fact]
    public void FittedCirclesAreSentToTheGlove()
    {
        HandSettings handSettings = new HandSettings
        {
            Connection = ConnectionType.Simulated
        };
        handSettings.Raw.Enabled = true;
        handSettings.Raw.LockSensorRange = true;
        for (int i = 0; i < 5; i++)
        {
            handSettings.Raw.SinMin[i] = 2000 + i;
            handSettings.Raw.SinMax[i] = 3000;
            handSettings.Raw.CosMin[i] = 2100;
            handSettings.Raw.CosMax[i] = 3100;
        }
        HandSession session = new HandSession(HandSide.Left, handSettings, "test");
        try
        {
            session.Start(legacyPipesEnabled: false);
            SimulatedGloveConnection glove = (SimulatedGloveConnection)session.Connection;
            Assert.True(WaitFor(() => glove.Circles.Count == 5, 5000), $"glove got {glove.Circles.Count} circles");
            Assert.Equal<int[]>(new int[4] { 2003, 3000, 2100, 3100 }, glove.Circles[3]);
            Assert.True(WaitFor(() => session.LastGloveReply?.StartsWith("Z:ok circle") ?? false, 2000));
        }
        finally
        {
            if (session != null)
            {
                ((IDisposable)session).Dispose();
            }
        }
    }

    [Fact]
    public void SetOpenAndClosedUseCurrentPose()
    {
        HandSettings handSettings = new HandSettings
        {
            Connection = ConnectionType.Simulated
        };
        HandSession session = new HandSession(HandSide.Left, handSettings, "test");
        try
        {
            session.Start(legacyPipesEnabled: false);
            Assert.True(WaitFor(() => session.History.Latest.HasValue, 3000));
            Thread.Sleep(400);
            float num = session.History.Latest.Value.Raw.Curl[2];
            Assert.True(session.SetCurlEndpoint(open: false));
            Assert.InRange<float>(handSettings.Curl[2].Max, num - 0.25f, num + 0.25f);
            Assert.True(session.SetCurlEndpoint(open: true));
            Assert.InRange<float>(handSettings.Curl[2].Min, 0f, 1f);
        }
        finally
        {
            if (session != null)
            {
                ((IDisposable)session).Dispose();
            }
        }
    }

    [Fact]
    public void SessionSwitchesGloveToRawModeAndBack()
    {
        HandSettings handSettings = new HandSettings
        {
            Connection = ConnectionType.Simulated
        };
        handSettings.Raw.Enabled = true;
        HandSession session = new HandSession(HandSide.Left, handSettings, "test");
        try
        {
            session.Start(legacyPipesEnabled: false);
            Assert.True(WaitFor(() => session.RawModeActive, 5000), "raw mode never became active: " + session.RawModeProblem);
            Assert.True(WaitFor(() => session.GloveInfo != null, 3000), "no info reply");
            Assert.Contains("fw=simulated", session.GloveInfo);
            Assert.True(WaitFor(() => session.History.Latest?.Raw.IsRawSensorFrame ?? false, 2000));
            handSettings.Raw.Enabled = false;
            Assert.True(WaitFor(() => !session.RawModeActive && session.GloveLive, 5000), "glove didn't leave raw mode");
            Assert.True(WaitFor(delegate
            {
                (GloveFrame, GloveFrame)? latest = session.History.Latest;
                return latest.HasValue && !latest.GetValueOrDefault().Item1.IsRawSensorFrame;
            }, 2000));
        }
        finally
        {
            if (session != null)
            {
                ((IDisposable)session).Dispose();
            }
        }
    }

    private static bool WaitFor(Func<bool> condition, int timeoutMs)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < timeoutMs)
        {
            if (condition())
            {
                return true;
            }
            Thread.Sleep(20);
        }
        return condition();
    }
}
