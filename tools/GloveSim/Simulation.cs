using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Processing;
using OpenGlovesHelper.Core.Settings;

namespace GloveSim;

public sealed record MotionConfig
{
    public double FistCloseSeconds { get; init; } = 0.12; // time to go fully open -> fist in the fast section
}

public sealed record PipelineMetrics(
    string Pipeline,
    double SlowRmsPercent,
    double SlowMaxPercent,
    double LagMilliseconds,
    double FastRmsPercent,
    double FastMaxPercent,
    double StillNoisePercent,
    double EndOffsetTurns);

public sealed class Trace
{
    public List<double> Time { get; } = [];
    public List<double> Truth { get; } = [];
    public Dictionary<string, List<double>> Estimates { get; } = new();
}

/// <summary>
/// Runs one hardware config through: 0-3 s calibration sweeps (firmware boot calibration window, helper learns
/// sensor range), 3-6 s second sweeps (helper: turn count reset with the hand open, then Auto range), then the
/// test: 8 s slow open/close, 8 fast fists, 3 s holding still, 1 s open.
/// </summary>
public static class Simulation
{
    public const string FirmwareFresh = "Firmware, fresh boot";
    public const string FirmwareSaved = "Firmware, saved sensor range";
    public const string HelperOwnUnwrap = "Helper raw, own turn counting";
    public const string HelperMedian1 = "Helper raw + firmware turns";
    public const string HelperMedian3 = "Helper raw + firmware turns, median 3";

    private const double CalibrationEnd = 3.0;
    private const double AutoRangeEnd = 6.0;
    private const double SlowEnd = AutoRangeEnd + 8.0;
    private const int FastFists = 8;
    private const double FastHold = 0.3;

    public static double Curl(double time, int finger, MotionConfig motion)
    {
        time -= finger * 0.015; // fingers don't move in perfect lockstep
        if (time < AutoRangeEnd)
        {
            // full open -> fist -> open sweeps, 1.5 s each
            double phase = (time % 1.5) / 1.5;
            return 0.5 - 0.5 * Math.Cos(2 * Math.PI * phase);
        }

        if (time < SlowEnd) return 0.5 - 0.5 * Math.Cos(2 * Math.PI * (time - AutoRangeEnd) / 2.0);

        double fastEnd = FastEnd(motion);
        if (time < fastEnd)
        {
            double cycle = 2 * (FastHold + motion.FistCloseSeconds);
            double within = (time - SlowEnd) % cycle;
            if (within < FastHold) return 0;
            within -= FastHold;
            if (within < motion.FistCloseSeconds) return SmoothStep(within / motion.FistCloseSeconds);
            within -= motion.FistCloseSeconds;
            if (within < FastHold) return 1;
            within -= FastHold;
            return 1 - SmoothStep(within / motion.FistCloseSeconds);
        }

        if (time < fastEnd + 3.0)
        {
            // holding still mid-curl, with a tiny physiological tremor
            return 0.4 + 0.002 * Math.Sin(2 * Math.PI * 9 * time);
        }

        // relax back to open over 0.4 s (a real finger can't jump)
        double relax = (time - fastEnd - 3.0) / 0.4;
        return relax >= 1 ? 0 : 0.4 * (1 - SmoothStep(relax));
    }

    private static double SmoothStep(double x) => x * x * (3 - 2 * x);

    private static double FastEnd(MotionConfig motion) => SlowEnd + FastFists * 2 * (FastHold + motion.FistCloseSeconds);

    public static double Duration(MotionConfig motion) => FastEnd(motion) + 3.0 + 1.0;

    public static (List<PipelineMetrics> Metrics, Trace IndexTrace) Run(HardwareConfig config, MotionConfig motion, int seed = 1)
    {
        var hardware = new HardwareModel(config, seed);
        var fresh = new FirmwareModel(null, config.FirmwareInterfilterSamples);
        var saved = new FirmwareModel(HardwareModel.IdealRange(config), config.FirmwareInterfilterSamples);

        var helpers = new Dictionary<string, (RawSensorMixer Mixer, RawSensorSettings Settings, double[] Min, double[] Max, bool FirmwareTurns)>
        {
            [HelperOwnUnwrap] = (new RawSensorMixer(), new RawSensorSettings { MedianWindow = 1 }, Filled(double.MaxValue), Filled(double.MinValue), false),
            [HelperMedian1] = (new RawSensorMixer(), new RawSensorSettings { MedianWindow = 1 }, Filled(double.MaxValue), Filled(double.MinValue), true),
            [HelperMedian3] = (new RawSensorMixer(), new RawSensorSettings { MedianWindow = 3 }, Filled(double.MaxValue), Filled(double.MinValue), true),
        };

        var samples = new Dictionary<string, List<(double Time, double[] Truth, double[] Estimate)>>
        {
            [FirmwareFresh] = [],
            [FirmwareSaved] = [],
            [HelperOwnUnwrap] = [],
            [HelperMedian1] = [],
            [HelperMedian3] = [],
        };

        double loopSeconds = config.LoopPeriodMicroseconds / 1e6;
        double readSeconds = (config.MuxDelayMicroseconds + 25) / 1e6;
        double duration = Duration(motion);
        double nextPacket = 0;
        double nextRawPacket = 0;
        bool helperTurnsReset = false;

        var sinRaw = new int[5];
        var cosRaw = new int[5];

        for (double time = 0; time < duration; time += loopSeconds)
        {
            // one firmware input-task pass: each finger's sin then cos, then the five splay channels
            var angles = new double[5];
            for (int finger = 0; finger < 5; finger++)
            {
                double sinTime = time + 2 * finger * readSeconds;
                double cosTime = sinTime + readSeconds;
                sinRaw[finger] = hardware.Read(HardwareModel.SensorVolts(config, FieldAt(config, finger, sinTime, false, motion)));
                cosRaw[finger] = hardware.Read(HardwareModel.SensorVolts(config, FieldAt(config, finger, cosTime, true, motion)));
                angles[finger] = HardwareModel.MagnetAngle(config, Curl(time, finger, motion));
            }

            for (int splay = 0; splay < 5; splay++) hardware.ReadSplay();

            fresh.Loop(sinRaw, cosRaw);
            saved.Loop(sinRaw, cosRaw);

            if (time >= nextPacket)
            {
                nextPacket += config.PacketPeriodMilliseconds / 1000;
                var truth = TruthAt(time, motion);
                samples[FirmwareFresh].Add((time, truth, fresh.FingerPosition.Select(value => value / 4095.0).ToArray()));
                samples[FirmwareSaved].Add((time, truth, saved.FingerPosition.Select(value => value / 4095.0).ToArray()));
            }

            if (time >= nextRawPacket)
            {
                nextRawPacket += config.RawPacketPeriodMilliseconds / 1000;
                var truth = TruthAt(time, motion);

                foreach (var (name, helper) in helpers)
                {
                    var frame = new GloveFrame();
                    for (int finger = 0; finger < 5; finger++)
                    {
                        frame.RawValues[$"({"ABCDE"[finger]}S)"] = sinRaw[finger];
                        frame.RawValues[$"({"ABCDE"[finger]}C)"] = cosRaw[finger];
                        if (helper.FirmwareTurns) frame.RawValues[$"({"ABCDE"[finger]}U)"] = fresh.TotalCentiTurns[finger];
                    }

                    // user procedure: hand open -> Reset turn count -> Auto range sweep
                    if (time >= CalibrationEnd && !helperTurnsReset) helper.Mixer.ResetRotation();
                    helper.Mixer.Apply(frame, helper.Settings, 4095);

                    var estimate = new double[5];
                    for (int finger = 0; finger < 5; finger++)
                    {
                        double turns = frame.Curl[finger];
                        if (time >= CalibrationEnd && time < AutoRangeEnd)
                        {
                            helper.Min[finger] = Math.Min(helper.Min[finger], turns);
                            helper.Max[finger] = Math.Max(helper.Max[finger], turns);
                        }

                        double span = helper.Max[finger] - helper.Min[finger];
                        estimate[finger] = span > 1e-6 ? Math.Clamp((turns - helper.Min[finger]) / span, 0, 1) : 0;
                    }

                    samples[name].Add((time, truth, estimate));
                }

                if (time >= CalibrationEnd) helperTurnsReset = true;
            }
        }

        var metrics = samples.Select(pair => Measure(pair.Key, pair.Value, config, motion)).ToList();

        var trace = new Trace();
        foreach (var (time, truth, _) in samples[FirmwareSaved].Where(sample => sample.Time >= SlowEnd - 1 && sample.Time < FastEnd(motion)))
        {
            trace.Time.Add(time);
            trace.Truth.Add(truth[1]);
        }

        foreach (var (name, list) in samples)
        {
            var selected = list.Where(sample => sample.Time >= SlowEnd - 1 && sample.Time < FastEnd(motion)).ToList();
            trace.Estimates[name] = trace.Time.Select(time => Nearest(selected, time)[1]).ToList();
        }

        return (metrics, trace);
    }

    private static double FieldAt(HardwareConfig config, int finger, double time, bool cos, MotionConfig motion)
    {
        double angle = HardwareModel.MagnetAngle(config, Curl(time, finger, motion));
        double left = HardwareModel.MagnetAngle(config, Curl(time, Math.Max(0, finger - 1), motion));
        double right = HardwareModel.MagnetAngle(config, Curl(time, Math.Min(4, finger + 1), motion));
        return HardwareModel.Field(config, angle, cos, left, right);
    }

    private static double[] TruthAt(double time, MotionConfig motion) => Enumerable.Range(0, 5).Select(finger => Curl(time, finger, motion)).ToArray();

    private static double[] Filled(double value) => Enumerable.Repeat(value, 5).ToArray();

    private static double[] Nearest(List<(double Time, double[] Truth, double[] Estimate)> samples, double time)
    {
        var best = samples[0];
        foreach (var sample in samples)
        {
            if (sample.Time > time) break;
            best = sample;
        }

        return best.Estimate;
    }

    private static PipelineMetrics Measure(string name, List<(double Time, double[] Truth, double[] Estimate)> samples, HardwareConfig config, MotionConfig motion)
    {
        double fastEnd = FastEnd(motion);
        var slow = samples.Where(sample => sample.Time >= AutoRangeEnd + 0.5 && sample.Time < SlowEnd).ToList();
        var fast = samples.Where(sample => sample.Time >= SlowEnd && sample.Time < fastEnd).ToList();
        var still = samples.Where(sample => sample.Time >= fastEnd + 0.5 && sample.Time < fastEnd + 3.0).ToList();
        var end = samples.Where(sample => sample.Time >= fastEnd + 3.5).ToList();

        // lag: shift the truth back until it best matches the estimate (slow section)
        double bestLag = 0, bestError = double.MaxValue;
        for (double lag = 0; lag <= 0.15; lag += 0.002)
        {
            double error = slow.Average(sample => Enumerable.Range(0, 5).Average(finger =>
                Math.Pow(sample.Estimate[finger] - Curl(sample.Time - lag, finger, motion), 2)));
            if (error < bestError)
            {
                bestError = error;
                bestLag = lag;
            }
        }

        double stillNoise = Enumerable.Range(0, 5).Average(finger =>
        {
            var values = still.Select(sample => sample.Estimate[finger]).ToList();
            double mean = values.Average();
            return Math.Sqrt(values.Average(value => Math.Pow(value - mean, 2)));
        });

        double endOffset = Enumerable.Range(0, 5).Select(finger => end.Average(sample => sample.Estimate[finger] - sample.Truth[finger]))
            .OrderByDescending(Math.Abs).First() * config.TurnsPerStroke;

        return new PipelineMetrics(
            name,
            Rms(slow) * 100,
            MaxError(slow) * 100,
            bestLag * 1000,
            Rms(fast) * 100,
            MaxError(fast) * 100,
            stillNoise * 100,
            endOffset);
    }

    private static double Rms(List<(double Time, double[] Truth, double[] Estimate)> samples) =>
        Math.Sqrt(samples.Average(sample => Enumerable.Range(0, 5).Average(finger => Math.Pow(sample.Estimate[finger] - sample.Truth[finger], 2))));

    private static double MaxError(List<(double Time, double[] Truth, double[] Estimate)> samples) =>
        samples.Max(sample => Enumerable.Range(0, 5).Max(finger => Math.Abs(sample.Estimate[finger] - sample.Truth[finger])));
}
