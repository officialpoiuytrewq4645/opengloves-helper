using System.Globalization;
using System.Text;
using GloveSim;

// Simulates the rotating-magnet finger sensors and compares the firmware's and the helper's processing.
// Usage: GloveSim [output directory]

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

// GloveSim analyze <recording.txt> [output directory]  -> analyse a real raw-mode recording
if (args.Length > 0 && args[0] == "analyze")
{
    var analysisDirectory = args.Length > 2 ? args[2] : Path.Combine(Environment.CurrentDirectory, "sim-output");
    Directory.CreateDirectory(analysisDirectory);
    Console.WriteLine(RecordingAnalysis.Run(args[1], analysisDirectory));
    return;
}

var outputDirectory = args.Length > 0 ? args[0] : Path.Combine(Environment.CurrentDirectory, "sim-output");
Directory.CreateDirectory(outputDirectory);

var report = new StringBuilder();
report.AppendLine("# Glove sensor simulation");
report.AppendLine();
report.AppendLine("Errors are % of a full finger stroke. Lag in ms. End offset = turns the count is off by after returning to open (non-zero = slipped turns, stays wrong until recalibrated).");
report.AppendLine();

var baseline = new HardwareConfig();
var normalMotion = new MotionConfig();

void Section(string title, string note, IEnumerable<(string Label, HardwareConfig Config, MotionConfig Motion)> runs)
{
    Console.WriteLine($"== {title}");
    report.AppendLine($"## {title}");
    report.AppendLine(note);
    report.AppendLine();
    report.AppendLine("| Case | Pipeline | Slow RMS | Slow max | Lag | Fast RMS | Fast max | Still noise | End offset (turns) |");
    report.AppendLine("|---|---|---|---|---|---|---|---|---|");

    foreach (var (label, config, motion) in runs)
    {
        var (metrics, _) = Simulation.Run(config, motion);
        foreach (var metric in metrics)
        {
            string row = $"| {label} | {metric.Pipeline} | {metric.SlowRmsPercent:F1} | {metric.SlowMaxPercent:F1} | {metric.LagMilliseconds:F0} | {metric.FastRmsPercent:F1} | {metric.FastMaxPercent:F1} | {metric.StillNoisePercent:F2} | {metric.EndOffsetTurns:+0.00;-0.00;0} |";
            report.AppendLine(row);
        }

        Console.WriteLine($"   {label} done");
    }

    report.AppendLine();
}

Section("Baseline (best guess of your glove)",
    "5 V sensors, 250 G, 3 turns/stroke, mux delay 30 µs, 5° placement error, 10% gain mismatch, fist closes in 120 ms.",
    [("baseline", baseline, normalMotion)]);

Section("Magnet strength vs sensor supply",
    "Weak magnets shrink the signal; at 5 V the sensor midpoint (2.5 V) is near the top of the ESP32's ~3.1 V input range, so strong magnets clip.",
    new[] { 60.0, 120, 250, 500, 1000 }.SelectMany(gauss => new[] { 5.0, 3.3 }.Select(volts =>
        ($"{gauss:F0} G @ {volts} V", baseline with { MagnetFieldGauss = gauss, SupplyVolts = volts }, normalMotion))));

Section("Finger speed vs turns per stroke",
    "The turn counter breaks if the magnet moves more than half a turn between two samples. Raw-mode packets are much slower than the firmware's internal loop.",
    new[] { 1.5, 3, 5 }.SelectMany(turns => new[] { 0.3, 0.12, 0.06, 0.03 }.Select(close =>
        ($"{turns} turns, fist in {close * 1000:F0} ms", baseline with { TurnsPerStroke = turns }, new MotionConfig { FistCloseSeconds = close }))));

Section("Firmware sin/cos median window (INTERFILTER_SAMPLES)",
    "The median runs over the last N loops; if the magnet turns too far within that window the median scrambles the angle.",
    new[] { 3.0, 5.0 }.SelectMany(turns => new[] { 10, 5, 3, 1 }.Select(samples =>
        ($"{turns} turns, fist in 60 ms, median {samples}", baseline with { TurnsPerStroke = turns, FirmwareInterfilterSamples = samples }, new MotionConfig { FistCloseSeconds = 0.06 }))));

Section("Mux delay",
    "Longer delay = less carry-over from the previous channel but a slower firmware loop.",
    new[] { 5.0, 15, 30, 80, 150 }.Select(delay => ($"{delay:F0} µs", baseline with { MuxDelayMicroseconds = delay }, normalMotion)));

Section("Sensor placement / off-axis distortion",
    "Sensors not exactly 90° apart, unequal strength, and off-axis harmonic distortion from the short bar magnet.",
    [
        ("ideal sensors", baseline with { SensorPlacementErrorDegrees = 0, SensorGainMismatch = 0, ThirdHarmonic = 0, SensorOffsetGauss = 0 }, normalMotion),
        ("baseline", baseline, normalMotion),
        ("15° placement error", baseline with { SensorPlacementErrorDegrees = 15 }, normalMotion),
        ("25% gain mismatch", baseline with { SensorGainMismatch = 0.25 }, normalMotion),
        ("10% harmonic distortion", baseline with { ThirdHarmonic = 0.10 }, normalMotion),
        ("all of the above", baseline with { SensorPlacementErrorDegrees = 15, SensorGainMismatch = 0.25, ThirdHarmonic = 0.10 }, normalMotion),
    ]);

Section("Glitches",
    "Occasional wild reads (loose wire, mux glitch). Both pipelines learn sensor range continuously, so one glitch can stretch it permanently.",
    new[] { 0.0, 0.0001, 0.001 }.Select(probability => ($"{probability * 100:F2}% of reads", baseline with { GlitchProbability = probability }, normalMotion)));

// trace plot: baseline fast fists, index finger
var (_, trace) = Simulation.Run(baseline, normalMotion);
var plot = new ScottPlot.Plot();
var times = trace.Time.ToArray();
var truthLine = plot.Add.ScatterLine(times, trace.Truth.ToArray());
truthLine.LegendText = "true finger";
truthLine.LineWidth = 3;
foreach (var (name, values) in trace.Estimates)
{
    var line = plot.Add.ScatterLine(times, values.ToArray());
    line.LegendText = name;
}

plot.Title("Index finger, baseline glove: end of slow section + fast fists");
plot.XLabel("seconds");
plot.YLabel("curl (0 open, 1 fist)");
plot.ShowLegend(ScottPlot.Alignment.LowerRight);
var tracePath = Path.Combine(outputDirectory, "fast-fist-trace.png");
plot.SavePng(tracePath, 1400, 600);

File.WriteAllText(Path.Combine(outputDirectory, "report.md"), report.ToString());
Console.WriteLine(report.ToString());
Console.WriteLine($"Wrote {outputDirectory}");
