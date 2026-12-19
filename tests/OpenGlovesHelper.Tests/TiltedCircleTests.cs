using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using OpenGlovesHelper.Core.Encoding;
using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Processing;
using OpenGlovesHelper.Core.Settings;
using Xunit;

namespace OpenGlovesHelper.Tests;

/// <summary>
/// The up/down sensor layout: the magnet spins ~5 turns per close and the two channels aren't a true 90° pair, so the
/// readings trace a tilted ellipse (cos = cos θ, sin = sin(θ + phase)). The fit must find the tilt, count turns
/// (no gap mode), and leave fingers that weren't moved alone.
/// </summary>
public class TiltedCircleTests
{
    private const double TruePhase = 30 * Math.PI / 180;

    private static (int Sin, int Cos) Reading(double turns, int finger)
    {
        double angle = 2 * Math.PI * turns;
        return ((int)Math.Round(2600 + 1100 * Math.Sin(angle + TruePhase)), (int)Math.Round(2650 + 300 * Math.Cos(angle)));
    }

    // only `movingFinger` moves; the others sit still with a little noise
    private static GloveFrame Packet(double turns, int movingFinger, Random random)
    {
        var line = new StringBuilder();
        for (int finger = 0; finger < 5; finger++)
        {
            var (sin, cos) = finger == movingFinger ? Reading(turns, finger) : (1500 + random.Next(-8, 9), 1500 + random.Next(-8, 9));
            line.Append($"({"ABCDE"[finger]}S){sin}({"ABCDE"[finger]}C){cos}({"ABCDE"[finger]}P)2048");
        }

        line.Append("F2047G2047");
        Assert.True(AlphaEncoding.TryDecode(line.ToString(), 4095, out GloveFrame frame));
        return frame;
    }

    // hold open, close through 5 turns, hold, reopen; ~25° per packet like the real glove
    private static IEnumerable<double> Strokes(int count)
    {
        for (int stroke = 0; stroke < count; stroke++)
        {
            foreach (var _ in Enumerable.Range(0, 20)) yield return 0;
            foreach (var step in Enumerable.Range(1, 72)) yield return 5.0 * step / 72;
            foreach (var _ in Enumerable.Range(0, 20)) yield return 5;
            foreach (var step in Enumerable.Range(1, 72)) yield return 5 - 5.0 * step / 72;
        }
    }

    [Fact]
    public void FindsTheTiltCountsTurnsAndLeavesStillFingersAlone()
    {
        var random = new Random(3);
        var mixer = new RawSensorMixer();
        var settings = new RawSensorSettings { MedianWindow = 1 };
        Array.Fill(settings.SinMin, 1000); // an older good fit on the other fingers
        Array.Fill(settings.SinMax, 3000);
        Array.Fill(settings.CosMin, 1100);
        Array.Fill(settings.CosMax, 3100);
        settings.LockSensorRange = true;

        foreach (double turns in Strokes(3)) mixer.Apply(Packet(turns, 4, random), settings, 4095);
        var messages = mixer.FitSensorRanges(settings);

        Assert.InRange(settings.Phase[4], TruePhase - 0.05, TruePhase + 0.05);
        Assert.Null(settings.WrapAngle[4]); // 5 turns per close: count turns, no gap
        Assert.InRange(settings.SinMax[4] - settings.SinMin[4], 2150, 2250);
        Assert.InRange(settings.CosMax[4] - settings.CosMin[4], 560, 640);
        for (int finger = 0; finger < 4; finger++)
        {
            Assert.Contains("kept the old range", messages[finger]);
            Assert.Equal(1000, settings.SinMin[finger]);
        }

        // replay: curl follows the turns with no lost or extra turns, and nothing is thrown away as a glitch
        mixer.ResetRotation();
        int glitchesBefore = mixer.Diagnostics[4].GlitchesRejected;
        double worst = 0;
        foreach (double turns in Strokes(2))
        {
            var frame = Packet(turns, 4, random);
            mixer.Apply(frame, settings, 4095);
            worst = Math.Max(worst, Math.Abs(frame.Curl[4] - turns));
        }

        Assert.True(worst < 0.03, $"curl off by up to {worst:F3} turns");
        Assert.Equal(glitchesBefore, mixer.Diagnostics[4].GlitchesRejected);
    }

    [Fact]
    public void DentedLoopCountsTurnsAroundItsDeepestPoint()
    {
        // a kidney: one side of the loop dents in to within 0.15 of the ellipse centre (like the real pinky). Around
        // that centre the dent flips the angle; around the deepest point inside the loop it can't.
        static (int Sin, int Cos) Dented(double turns)
        {
            double angle = 2 * Math.PI * turns;
            double radius = 1 - 0.85 * Math.Exp(-Math.Pow(Math.Atan2(Math.Sin(angle - 0.6), Math.Cos(angle - 0.6)) / 0.5, 2));
            return ((int)Math.Round(2600 + 1100 * radius * Math.Sin(angle)), (int)Math.Round(2650 + 300 * radius * Math.Cos(angle)));
        }

        GloveFrame Packet(double turns)
        {
            var (sin, cos) = Dented(turns);
            Assert.True(AlphaEncoding.TryDecode($"(BS){sin}(BC){cos}(BP)2048F2047G2047", 4095, out GloveFrame frame));
            return frame;
        }

        var mixer = new RawSensorMixer();
        var settings = new RawSensorSettings { MedianWindow = 1 };
        foreach (double turns in Strokes(3)) mixer.Apply(Packet(turns), settings, 4095);
        var messages = mixer.FitSensorRanges(settings);
        Assert.True(settings.WrapAngle[1] == null, messages[1]);
        Assert.NotNull(settings.TurnCentreSin[1]);

        mixer.ResetRotation();
        double start = 0, deepest = 0, end = 0;
        bool first = true;
        foreach (double turns in Strokes(2))
        {
            var frame = Packet(turns);
            mixer.Apply(frame, settings, 4095);
            if (first) (start, first) = (frame.Curl[1], false);
            deepest = Math.Max(deepest, Math.Abs(frame.Curl[1] - start));
            end = frame.Curl[1];
        }

        Assert.Equal(0, mixer.Diagnostics[1].GlitchesRejected);
        Assert.InRange(deepest, 4.8, 5.2); // the full 5 turns, none lost in the dent
        Assert.InRange(end - start, -0.05, 0.05); // back to where it started
    }

    [Fact]
    public void GloveTurnCountDecidesWhenPacketsSkipPartOfTheLoop()
    {
        // fast closes: every packet jumps ~100°, always skipping the same 40° stretch of the loop, so one 30° slice
        // never gets a reading. The glove's own counter (U, centi-turns) saw the 5 turns.
        var mixer = new RawSensorMixer();
        var settings = new RawSensorSettings { MedianWindow = 1 };
        foreach (int stroke in Enumerable.Range(0, 4))
        {
            foreach (double turns in new[] { 0.0 }.Concat(Enumerable.Range(1, 18).Select(step => 5.0 * step / 18)).Concat(Enumerable.Range(1, 18).Select(step => 5 - 5.0 * step / 18)))
            {
                double degrees = turns * 360 % 360;
                if (degrees > 100 && degrees < 140) continue; // the skipped stretch
                var (sin, cos) = Reading(turns, 1);
                Assert.True(AlphaEncoding.TryDecode($"(BS){sin}(BC){cos}(BP)2048(BU){(int)Math.Round(turns * 100)}F2047G2047", 4095, out GloveFrame frame));
                mixer.Apply(frame, settings, 4095);
            }
        }

        var messages = mixer.FitSensorRanges(settings);
        Assert.True(settings.WrapAngle[1] == null, messages[1]);
        Assert.Contains("glove counted 5.0 turns", messages[1]);
    }

    [Fact]
    public void UprightPartialArcKeepsTheOldFit()
    {
        // less than a turn, no tilt: the upright fit (and gap mode) as before
        var samples = Enumerable.Range(0, 200).Select(index =>
        {
            double angle = -2.0 + 3.5 * index / 199;
            return (2500 + 900 * Math.Sin(angle), 2600 + 900 * Math.Cos(angle));
        }).ToList();
        var fit = SensorEllipseFit.Fit(samples)!;
        Assert.Equal(0, fit.Phase);
        Assert.InRange(fit.SinCenter, 2480, 2520);
        Assert.InRange(fit.CosRadius, 880, 920);
    }

    [Fact]
    public void UnitCircleRemovesTheTilt()
    {
        for (double angle = -3; angle < 3; angle += 0.25)
        {
            var point = SensorEllipseFit.ToUnitCircle(Math.Sin(angle + TruePhase), Math.Cos(angle), TruePhase);
            Assert.InRange(Math.Atan2(point.Sin, point.Cos) - angle, -1e-9, 1e-9);
        }
    }
}
