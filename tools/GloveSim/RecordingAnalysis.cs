using System.Globalization;
using System.Text;
using OpenGlovesHelper.Core.Connections;
using OpenGlovesHelper.Core.Encoding;
using OpenGlovesHelper.Core.Processing;
using OpenGlovesHelper.Core.Settings;

namespace GloveSim;

/// <summary>
/// Analyses a raw-mode recording from the helper (Raw tab → Record): per finger sin/cos range, resting noise,
/// how circular the sin/cos pair is (offsets, gain ratio, phase error from 90°), turns travelled, the fastest
/// rotation between packets, and whether the firmware's turn count agrees with the helper's angle.
/// </summary>
public static class RecordingAnalysis
{
    private const string Fingers = "ABCDE";
    private static readonly string[] Names = ["Thumb", "Index", "Middle", "Ring", "Pinky"];

    private sealed record Sample(double Seconds, int Sin, int Cos, int Splay, int CentiTurns);

    public static string Run(string recordingPath, string outputDirectory)
    {
        var rows = ReplayGloveConnection.Load(recordingPath);
        var perFinger = Enumerable.Range(0, 5).Select(_ => new List<Sample>()).ToArray();
        var report = new StringBuilder();

        foreach (var (milliseconds, line) in rows)
        {
            var map = AlphaEncoding.ParseToMap(line);
            for (int finger = 0; finger < 5; finger++)
            {
                char letter = Fingers[finger];
                if (!map.TryGetValue($"({letter}S)", out int sin) || !map.TryGetValue($"({letter}C)", out int cos)) continue;
                map.TryGetValue($"({letter}P)", out int splay);
                map.TryGetValue($"({letter}U)", out int turns);
                perFinger[finger].Add(new Sample(milliseconds / 1000.0, sin, cos, splay, turns));
            }
        }

        double duration = rows.Count > 1 ? (rows[^1].Milliseconds - rows[0].Milliseconds) / 1000.0 : 0;
        report.AppendLine($"# Recording analysis: {Path.GetFileName(recordingPath)}");
        report.AppendLine();
        report.AppendLine($"{rows.Count} packets over {duration:F1} s ({rows.Count / Math.Max(duration, 0.001):F0}/s)");
        report.AppendLine();
        report.AppendLine("| Finger | sin range | cos range | rest noise (sin/cos, 1σ) | signal/noise | circle: gain ratio | phase error | radius wobble | turns travelled (firmware) | fastest move / packet | helper vs firmware turns |");
        report.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");

        // helper's real mixer replaying the recording (sensor ranges learned from the recording itself)
        var mixer = new RawSensorMixer();
        var settings = new RawSensorSettings { MedianWindow = 1 };
        var helperTurns = Enumerable.Range(0, 5).Select(_ => new List<double>()).ToArray();
        foreach (var (_, line) in rows)
        {
            if (!AlphaEncoding.TryDecode(line, 4095, out var frame)) continue;
            mixer.Apply(frame, settings, 4095);
        }

        // second pass with the ranges now learned, so the comparison isn't polluted by the learning period
        mixer = new RawSensorMixer();
        settings.LockSensorRange = true;
        foreach (var (_, line) in rows)
        {
            if (!AlphaEncoding.TryDecode(line, 4095, out var frame)) continue;
            mixer.Apply(frame, settings, 4095);
            for (int finger = 0; finger < 5; finger++) helperTurns[finger].Add(frame.Curl[finger]);
        }

        var fitWobble = new double[5];
        var minMaxWobble = new double[5];
        var fitSummary = new string?[5];

        for (int finger = 0; finger < 5; finger++)
        {
            var samples = perFinger[finger];
            if (samples.Count < 10)
            {
                report.AppendLine($"| {Names[finger]} | no data |");
                continue;
            }

            int sinMin = samples.Min(sample => sample.Sin), sinMax = samples.Max(sample => sample.Sin);
            int cosMin = samples.Min(sample => sample.Cos), cosMax = samples.Max(sample => sample.Cos);

            // resting noise: the quietest 1 s window
            double restNoise = double.MaxValue, restSinNoise = 0, restCosNoise = 0;
            int window = Math.Max(10, (int)(samples.Count / Math.Max(duration, 1)));
            for (int start = 0; start + window <= samples.Count; start += window / 2)
            {
                var slice = samples.Skip(start).Take(window).ToList();
                double sinDeviation = Deviation(slice.Select(sample => (double)sample.Sin));
                double cosDeviation = Deviation(slice.Select(sample => (double)sample.Cos));
                if (sinDeviation + cosDeviation < restNoise)
                {
                    restNoise = sinDeviation + cosDeviation;
                    restSinNoise = sinDeviation;
                    restCosNoise = cosDeviation;
                }
            }

            // circle quality from the samples normalised to ±1
            double sinCenter = (sinMin + sinMax) / 2.0, sinHalf = Math.Max(1, (sinMax - sinMin) / 2.0);
            double cosCenter = (cosMin + cosMax) / 2.0, cosHalf = Math.Max(1, (cosMax - cosMin) / 2.0);
            var normalised = samples.Select(sample => ((sample.Sin - sinCenter) / sinHalf, (sample.Cos - cosCenter) / cosHalf)).ToList();
            double crossTerm = normalised.Average(point => point.Item1 * point.Item2);
            double phaseErrorDegrees = Math.Asin(Math.Clamp(2 * crossTerm, -1, 1)) * 180 / Math.PI;
            var radii = normalised.Select(point => Math.Sqrt(point.Item1 * point.Item1 + point.Item2 * point.Item2)).ToList();
            double radiusWobble = Deviation(radii) / Math.Max(radii.Average(), 1e-6) * 100;

            // same check with the centre/size found by an ellipse fit instead of min/max (works on partial turns)
            var fit = OpenGlovesHelper.Core.Processing.SensorEllipseFit.Fit(samples.Select(sample => ((double)sample.Sin, (double)sample.Cos)).ToList());
            if (fit != null)
            {
                var fitted = samples.Select(sample => ((sample.Sin - fit.SinCenter) / fit.SinRadius, (sample.Cos - fit.CosCenter) / fit.CosRadius)).ToList();
                var fittedRadii = fitted.Select(point => Math.Sqrt(point.Item1 * point.Item1 + point.Item2 * point.Item2)).ToList();
                fitWobble[finger] = Deviation(fittedRadii) / Math.Max(fittedRadii.Average(), 1e-6) * 100;
                fitSummary[finger] = string.Create(CultureInfo.InvariantCulture,
                    $"sin {fit.SinCenter:F0}±{fit.SinRadius:F0} (min/max said {sinCenter:F0}±{sinHalf:F0}), cos {fit.CosCenter:F0}±{fit.CosRadius:F0} (min/max said {cosCenter:F0}±{cosHalf:F0})");
                minMaxWobble[finger] = radiusWobble;
            }

            double turnsMin = samples.Min(sample => sample.CentiTurns) / 100.0, turnsMax = samples.Max(sample => sample.CentiTurns) / 100.0;

            // fastest rotation between consecutive packets, from the firmware's count (it can't alias)
            double fastest = 0;
            for (int index = 1; index < samples.Count; index++)
                fastest = Math.Max(fastest, Math.Abs(samples[index].CentiTurns - samples[index - 1].CentiTurns) / 100.0);

            // helper total vs firmware total: both are relative, compare their changes from the first sample
            var helper = helperTurns[finger];
            double firmwareStart = samples[0].CentiTurns / 100.0;
            double helperStart = helper.Count > 0 ? helper[0] : 0;
            double worstDisagreement = 0;
            for (int index = 0; index < Math.Min(helper.Count, samples.Count); index++)
                worstDisagreement = Math.Max(worstDisagreement, Math.Abs((helper[index] - helperStart) - (samples[index].CentiTurns / 100.0 - firmwareStart)));

            double signalToNoise = Math.Min(sinHalf / Math.Max(restSinNoise, 0.5), cosHalf / Math.Max(restCosNoise, 0.5));

            report.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| {Names[finger]} | {sinMin}-{sinMax} ({sinMax - sinMin}) | {cosMin}-{cosMax} ({cosMax - cosMin}) | {restSinNoise:F1} / {restCosNoise:F1} | {signalToNoise:F0}:1 | {cosHalf / sinHalf:F2} | {phaseErrorDegrees:+0;-0}° | {radiusWobble:F0}% | {turnsMax - turnsMin:F2} ({turnsMin:F2} to {turnsMax:F2}) | {fastest:F2} turn | {worstDisagreement:F2} turn |"));

            SavePlots(outputDirectory, Names[finger], samples, normalised);
        }

        report.AppendLine();
        report.AppendLine("## Sensor centre: min/max vs ellipse fit");
        report.AppendLine("Radius wobble after normalising (lower = the centre/size are right, so the angle is less distorted).");
        report.AppendLine();
        report.AppendLine("| Finger | wobble, min/max | wobble, ellipse fit | fitted ranges |");
        report.AppendLine("|---|---|---|---|");
        for (int finger = 0; finger < 5; finger++)
        {
            if (fitSummary[finger] == null) continue;
            report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| {Names[finger]} | {minMaxWobble[finger]:F0}% | {fitWobble[finger]:F0}% | {fitSummary[finger]} |"));
        }

        report.AppendLine();
        report.AppendLine("- **signal/noise**: half the swing ÷ resting noise. Under ~20:1 the angle gets visibly jittery.");
        report.AppendLine("- **gain ratio / phase error / radius wobble**: a perfect sensor pair draws a circle (ratio 1, 0°, 0%). Big wobble = distorted waves (off-axis sensors, clipping, a weak or uneven magnet).");
        report.AppendLine("- **fastest move / packet**: must stay well under 0.5 turn, or counting from packets alone would slip (the firmware count covers it).");
        report.AppendLine("- **helper vs firmware turns**: should stay well under 0.5; bigger means the two angle calculations disagree.");

        var text = report.ToString();
        File.WriteAllText(Path.Combine(outputDirectory, "recording-analysis.md"), text);
        return text;
    }

    private static double Deviation(IEnumerable<double> values)
    {
        var list = values.ToList();
        double mean = list.Average();
        return Math.Sqrt(list.Average(value => (value - mean) * (value - mean)));
    }

    private static void SavePlots(string outputDirectory, string name, List<Sample> samples, List<(double Sin, double Cos)> normalised)
    {
        var times = samples.Select(sample => sample.Seconds).ToArray();

        var timePlot = new ScottPlot.Plot();
        var sinLine = timePlot.Add.ScatterLine(times, samples.Select(sample => (double)sample.Sin).ToArray());
        sinLine.LegendText = "sin sensor";
        var cosLine = timePlot.Add.ScatterLine(times, samples.Select(sample => (double)sample.Cos).ToArray());
        cosLine.LegendText = "cos sensor";
        var turnAxis = timePlot.Axes.Right;
        var turnLine = timePlot.Add.ScatterLine(times, samples.Select(sample => sample.CentiTurns / 100.0).ToArray());
        turnLine.LegendText = "firmware turns (right axis)";
        turnLine.Axes.YAxis = turnAxis;
        turnLine.LineWidth = 2;
        timePlot.Title($"{name}: raw sensors and turn count");
        timePlot.XLabel("seconds");
        timePlot.YLabel("ADC counts");
        turnAxis.Label.Text = "turns";
        timePlot.ShowLegend(ScottPlot.Alignment.UpperLeft);
        timePlot.SavePng(Path.Combine(outputDirectory, $"rec-{name.ToLowerInvariant()}-time.png"), 1100, 380);

        var circlePlot = new ScottPlot.Plot();
        var path = circlePlot.Add.ScatterPoints(normalised.Select(point => point.Cos).ToArray(), normalised.Select(point => point.Sin).ToArray());
        path.MarkerSize = 3;
        var reference = Enumerable.Range(0, 361).Select(degree => degree * Math.PI / 180).ToArray();
        var circle = circlePlot.Add.ScatterLine(reference.Select(Math.Cos).ToArray(), reference.Select(Math.Sin).ToArray());
        circle.LinePattern = ScottPlot.LinePattern.Dashed;
        circlePlot.Title($"{name}: sin vs cos (ideal = dashed circle)");
        circlePlot.Axes.SquareUnits();
        circlePlot.SavePng(Path.Combine(outputDirectory, $"rec-{name.ToLowerInvariant()}-circle.png"), 380, 380);
    }
}
