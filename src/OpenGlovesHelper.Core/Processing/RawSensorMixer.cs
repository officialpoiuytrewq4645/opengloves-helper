using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Settings;

namespace OpenGlovesHelper.Core.Processing;

/// <summary>
/// Helper-side version of the firmware's sinCosMix(): turns raw rack-and-pinion Hall readings into finger curl.
/// Raw packets carry (xS) sin, (xC) cos and (xP) splay readings per finger x = A..E.
/// Output curl is in pinion turns (unbounded, multi-turn); the curl channel's Min/Max range (Auto range) maps
/// that to 0..1. Sensors without a usable cos channel (pots, MIXING_NONE) are passed through linearly.
/// </summary>
public sealed class RawSensorMixer
{
    private const string FingerLetters = "ABCDE";
    private const int MinimumSensorSpan = 40; // raw units; below this the sensor range isn't learned yet
    private const double MinimumFitRadius = 60; // raw units; a fitted swing smaller than this is noise, not movement

    private readonly Queue<int>[] _sinWindows = Enumerable.Range(0, 5).Select(_ => new Queue<int>()).ToArray();
    private readonly Queue<int>[] _cosWindows = Enumerable.Range(0, 5).Select(_ => new Queue<int>()).ToArray();
    private readonly double[] _previousAngle = new double[5];
    private readonly bool[] _previousAngleValid = new bool[5];
    private readonly int[] _turns = new int[5];
    private readonly int[] _firmwareTurnBaseline = new int[5];
    private readonly bool[] _captureFirmwareBaseline = Enumerable.Repeat(true, 5).ToArray();

    public FingerDiagnostics[] Diagnostics { get; } = Enumerable.Range(0, 5).Select(_ => new FingerDiagnostics()).ToArray();

    // recent (sin, cos) per finger for FitSensorRanges
    private const int FitBufferSize = 4000;
    private readonly Queue<(double Sin, double Cos)>[] _fitSamples = Enumerable.Range(0, 5).Select(_ => new Queue<(double, double)>()).ToArray();

    // the glove's own turn count (centi-turns, counted ~1000x/s) alongside the fit samples, when the firmware sends it
    private readonly Queue<int>[] _fitFirmwareTurns = Enumerable.Range(0, 5).Select(_ => new Queue<int>()).ToArray();

    // the glove counted at least this many turns while the fit samples were taken: the finger turns all the way round,
    // however patchily the (slow) packets sampled the loop
    private const double FirmwareMultiTurnSpan = 1.5;
    private readonly object _fitLock = new();

    /// <summary>
    /// Sets each sensor's centre/swing from an ellipse fit over the recent samples (move every finger through its
    /// full range first) and locks the range. Works even though the magnet turns less than a full turn per stroke,
    /// where min/max learning gets the centre wrong. Returns a line per finger describing the result.
    /// </summary>
    /// <summary>Most recent (sin, cos) samples for one finger, oldest first (for the calibration view).</summary>
    public (double Sin, double Cos)[] GetRecentSamples(int finger, int count)
    {
        lock (_fitLock) return _fitSamples[finger].Skip(Math.Max(0, _fitSamples[finger].Count - count)).ToArray();
    }

    public string[] FitSensorRanges(RawSensorSettings settings)
    {
        settings.EnsureSize();
        var results = new string[5];
        for (int finger = 0; finger < 5; finger++)
        {
            List<(double, double)> samples;
            double firmwareTurnSpan;
            lock (_fitLock)
            {
                samples = _fitSamples[finger].ToList();
                firmwareTurnSpan = _fitFirmwareTurns[finger].Count == 0 ? 0 : (_fitFirmwareTurns[finger].Max() - _fitFirmwareTurns[finger].Min()) / 100.0;
            }

            var fit = SensorEllipseFit.Fit(samples);
            // a finger that wasn't moved is just a blob of noise: an ellipse fitted to it means nothing
            if (fit == null || Math.Min(fit.SinRadius, fit.CosRadius) < MinimumFitRadius)
            {
                results[finger] = "not enough movement to fit - kept the old range";
                continue;
            }

            settings.SinMin[finger] = (int)Math.Round(fit.SinCenter - fit.SinRadius);
            settings.SinMax[finger] = (int)Math.Round(fit.SinCenter + fit.SinRadius);
            settings.CosMin[finger] = (int)Math.Round(fit.CosCenter - fit.CosRadius);
            settings.CosMax[finger] = (int)Math.Round(fit.CosCenter + fit.CosRadius);

            settings.Phase[finger] = fit.Phase;
            settings.TurnCentreSin[finger] = null;
            settings.TurnCentreCos[finger] = null;
            var points = samples.Select(sample => SensorEllipseFit.ToUnitCircle((sample.Item1 - fit.SinCenter) / fit.SinRadius, (sample.Item2 - fit.CosCenter) / fit.CosRadius, fit.Phase)).ToList();

            // readings that go all the way round: measure around the point deepest inside the loop, so dents in the
            // shape can't pass close to (or across) the centre; every reading counts, near the centre or not
            string centreNote = "";
            bool multiTurn = firmwareTurnSpan >= FirmwareMultiTurnSpan;
            if (multiTurn || GoesAllTheWayRound(points))
            {
                var (centreSin, centreCos, clearance) = DeepestPoint(points);
                settings.TurnCentreSin[finger] = centreSin;
                settings.TurnCentreCos[finger] = centreCos;
                centreNote = $", turn centre moved {Math.Sqrt(centreSin * centreSin + centreCos * centreCos):F2} (clearance {clearance:F2})";
            }

            var gap = LargestGap(points, settings.TurnCentreSin[finger] ?? 0, settings.TurnCentreCos[finger] ?? 0, innerFilter: settings.TurnCentreSin[finger] == null);
            settings.WrapAngle[finger] = gap.Degrees >= MinimumGapDegrees && !multiTurn ? gap.Center : null;
            if (firmwareTurnSpan > 0) centreNote += $", glove counted {firmwareTurnSpan:F1} turns";
            string tilt = Math.Abs(fit.Phase) > 0 ? $", tilt {fit.Phase * 180 / Math.PI:F0}° corrected" : "";
            results[finger] = $"sin {fit.SinCenter:F0}±{fit.SinRadius:F0}, cos {fit.CosCenter:F0}±{fit.CosRadius:F0}{tilt}{centreNote} ({samples.Count} samples), " +
                              (settings.WrapAngle[finger] != null ? $"covers {360 - gap.Degrees:F0}° - no turn counting" : $"covers a full turn - counting turns");
        }

        settings.LockSensorRange = true;
        return results;
    }

    public sealed class FingerDiagnostics
    {
        public int Sin { get; set; }
        public int Cos { get; set; }
        public double Angle { get; set; }
        public int Turns { get; set; }
        public bool Linear { get; set; }
        public bool FirmwareTurnCount { get; set; }
        public bool UsingFirmwareAngle { get; set; }
        public bool SingleTurn { get; set; }
        public int GlitchesRejected { get; set; }
        public bool LastWasGlitch { get; set; }

        // tilt removed from this finger's readings (radians, 0 = upright ellipse)
        public double Phase { get; set; }
    }

    public static bool IsRawPacket(GloveFrame frame) => FingerLetters.Any(letter => frame.RawValues.ContainsKey($"({letter}S)"));

    /// <summary>Rewrites the frame's curl/splay from raw readings. Returns false if this isn't a raw packet.</summary>
    public bool Apply(GloveFrame frame, RawSensorSettings settings, int maxAnalogValue)
    {
        if (!IsRawPacket(frame)) return false;
        settings.EnsureSize();
        float max = Math.Max(1, maxAnalogValue);

        for (int finger = 0; finger < 5; finger++)
        {
            char letter = FingerLetters[finger];
            if (!frame.RawValues.TryGetValue($"({letter}S)", out int sinRaw)) continue;
            frame.RawValues.TryGetValue($"({letter}C)", out int cosRaw);

            int sin = Median(_sinWindows[finger], sinRaw, settings.MedianWindow);
            int cos = Median(_cosWindows[finger], cosRaw, settings.MedianWindow);

            if (!settings.LockSensorRange)
            {
                settings.SinMin[finger] = Math.Min(settings.SinMin[finger], sin);
                settings.SinMax[finger] = Math.Max(settings.SinMax[finger], sin);
                settings.CosMin[finger] = Math.Min(settings.CosMin[finger], cos);
                settings.CosMax[finger] = Math.Max(settings.CosMax[finger], cos);
            }

            lock (_fitLock)
            {
                _fitSamples[finger].Enqueue((sin, cos));
                while (_fitSamples[finger].Count > FitBufferSize) _fitSamples[finger].Dequeue();
                if (frame.RawValues.TryGetValue($"({letter}U)", out int firmwareCentiTurnsForFit))
                {
                    _fitFirmwareTurns[finger].Enqueue(firmwareCentiTurnsForFit);
                    while (_fitFirmwareTurns[finger].Count > FitBufferSize) _fitFirmwareTurns[finger].Dequeue();
                }
            }

            var diagnostics = Diagnostics[finger];
            diagnostics.Sin = sin;
            diagnostics.Cos = cos;

            bool hasCos = settings.CosMax[finger] - settings.CosMin[finger] >= MinimumSensorSpan;
            bool hasSin = settings.SinMax[finger] - settings.SinMin[finger] >= MinimumSensorSpan;
            diagnostics.Linear = !hasCos;

            if (!hasCos)
            {
                frame.Curl[finger] = sin / max;
                diagnostics.SingleTurn = false;
            }
            else if (hasSin)
            {
                // tilt removed, so a good fit puts every reading on (or, for a dented loop, inside) the unit circle
                var (sinScaled, cosScaled) = UnitCircle(finger, settings, sin, cos);
                double angle = SensorAngle(finger, settings, sin, cos);
                diagnostics.Phase = settings.Phase[finger];
                diagnostics.LastWasGlitch = false;
                diagnostics.Angle = angle;

                // once the circle is fitted, a point well off it can't be a real rotation (a real one moves along
                // the circle): it's an electrical glitch, so hold the last good value instead of jumping. A loop
                // measured around its deepest point can have real readings well inside the circle (dents): only
                // readings far outside count as glitches there.
                double radius = Math.Sqrt(sinScaled * sinScaled + cosScaled * cosScaled);
                bool offCircle = settings.TurnCentreSin[finger] != null ? radius > 1 + OutsideTolerance : Math.Abs(radius - 1) > OnCircleTolerance;
                if (settings.LockSensorRange && offCircle)
                {
                    frame.Curl[finger] = _lastGoodCurl[finger];
                    diagnostics.GlitchesRejected++;
                    diagnostics.LastWasGlitch = true;
                    goto Splay;
                }

                if (settings.WrapAngle[finger] is { } wrap)
                {
                    // less than a full turn: measure from the unused gap, 0 at one end of the arc, 1 a full turn later
                    double fromGap = angle - wrap;
                    while (fromGap < 0) fromGap += 2 * Math.PI;
                    while (fromGap >= 2 * Math.PI) fromGap -= 2 * Math.PI;
                    float curl = (float)(fromGap / (2 * Math.PI));

                    // the finger never travels through the gap, so jumping straight from one end to the other means a
                    // reading slipped just past an end: stay at the end it came from
                    float last = _lastGoodCurl[finger];
                    if (_hasLastGood[finger])
                    {
                        if (settings.OpenAngle[finger] is { } openAngle && settings.ClosedAngle[finger] is { } closedAngle)
                        {
                            // ends known: a reading in the gap on the far side from where the finger was is a wrap
                            float openCurl = CurlFromGap(openAngle, wrap), closedCurl = CurlFromGap(closedAngle, wrap);
                            float low = Math.Min(openCurl, closedCurl), high = Math.Max(openCurl, closedCurl), middle = (low + high) / 2;
                            if (last <= middle && curl > high) curl = low;
                            else if (last > middle && curl < low) curl = high;
                        }
                        else if ((last < 0.25f && curl > 0.75f) || (last > 0.75f && curl < 0.25f))
                        {
                            curl = last < 0.5f ? 0f : 1f;
                        }
                    }

                    frame.Curl[finger] = curl;
                    _lastGoodCurl[finger] = curl;
                    _hasLastGood[finger] = true;
                    diagnostics.Angle = angle;
                    diagnostics.Turns = 0;
                    diagnostics.SingleTurn = true;
                    diagnostics.FirmwareTurnCount = false;
                    diagnostics.UsingFirmwareAngle = false;
                    goto Splay;
                }

                // counting turns: not single-turn (this used to stay set from an older gap calibration, so Capture
                // range treated the finger as single-turn and put it back into gap mode)
                diagnostics.SingleTurn = false;
                bool useFirmwareTotal = false;
                double firmwareFallback = 0;

                if (frame.RawValues.TryGetValue($"({letter}U)", out int firmwareCentiTurns))
                {
                    // the firmware counts turns ~1000x/s; packets are too slow to count fast fists themselves.
                    // Take the whole turn from the firmware's count, the fine angle from our own (tunable) maths.
                    double fineTurns = angle / (2 * Math.PI);
                    int firmwareTurn = (int)Math.Round(firmwareCentiTurns / 100.0 - fineTurns);
                    if (_captureFirmwareBaseline[finger])
                    {
                        _firmwareTurnBaseline[finger] = firmwareTurn;
                        _captureFirmwareBaseline[finger] = false;
                    }

                    _turns[finger] = firmwareTurn - _firmwareTurnBaseline[finger];
                    diagnostics.FirmwareTurnCount = true;

                    // with distorted (square-ish) waves the two angle estimates can drift apart; near half a turn
                    // the rounding above could pick the wrong turn, so trust the firmware's value outright there
                    double firmwareTotal = firmwareCentiTurns / 100.0 - _firmwareTurnBaseline[finger];
                    double helperTotal = fineTurns + _turns[finger];
                    useFirmwareTotal = Math.Abs(helperTotal - firmwareTotal) > 0.3;
                    if (useFirmwareTotal) firmwareFallback = firmwareTotal;
                }
                // otherwise unwrap here: a real rotation can't move more than half a turn between samples, so a
                // bigger jump means the angle crossed ±π (same rule as the firmware). Fine for slow movement only.
                else if (_previousAngleValid[finger])
                {
                    double delta = angle - _previousAngle[finger];
                    if (delta > Math.PI) _turns[finger]--;
                    else if (delta < -Math.PI) _turns[finger]++;
                }

                _previousAngle[finger] = angle;
                _previousAngleValid[finger] = true;

                double totalTurns = (angle + 2 * Math.PI * _turns[finger]) / (2 * Math.PI);
                frame.Curl[finger] = (float)(useFirmwareTotal ? firmwareFallback : totalTurns);
                _lastGoodCurl[finger] = frame.Curl[finger];
                diagnostics.UsingFirmwareAngle = useFirmwareTotal;
                diagnostics.Angle = angle;
                diagnostics.Turns = _turns[finger];
            }

            Splay:
            if (frame.RawValues.TryGetValue($"({letter}P)", out int splayRaw))
            {
                frame.Splay[finger] = (splayRaw / max - 0.5f) * 2f;
                frame.HasSplay = true;
            }
        }

        frame.HasJointData = false;
        frame.FillJointsFromCurl();
        frame.IsRawSensorFrame = true;
        return true;
    }

    /// <summary>Forgets the accumulated turn count (do this with fingers fully open, then re-run Auto range).</summary>
    /// <summary>
    /// The glove's own turn count that this app treats as turn 0 for a finger (set by Zero turn count), or null if
    /// not known yet. Sent to the glove with the calibration so its turn counting lines up exactly with ours.
    /// </summary>
    public int? FirmwareTurnZero(int finger) => _captureFirmwareBaseline[finger] ? null : _firmwareTurnBaseline[finger];

    public void ResetRotation()
    {
        Array.Clear(_turns);
        Array.Clear(_previousAngleValid);
        Array.Fill(_captureFirmwareBaseline, true);
    }

    // a finger needs a clear unused part of the circle for gap-based measuring; smaller than this, count turns
    // Gap measuring needs real margin: a finger that leaves less unused (the thumb, ~0.96 turn = ~14° gap) flips
    // across it with a little extra travel or noise, so it counts turns instead (with the glove's fast counter).
    private const double MinimumGapDegrees = 60;

    // how far off the fitted circle (fraction of its radius) a point may be and still count as a real position
    private const double OnCircleTolerance = 0.3;

    // dented loops (measured around their deepest point): readings inside the circle are real, only ones this far
    // outside it are glitches
    private const double OutsideTolerance = 0.6;

    private readonly float[] _lastGoodCurl = new float[5];
    private readonly bool[] _hasLastGood = new bool[5];

    /// <summary>
    /// Largest angular gap (degrees, and its middle in radians) in unit-circle points around a centre. With the inner
    /// filter only points near the circle count (glitches - both sensors jumping together - land off it and would fill
    /// the gap); a dented loop measured around its deepest point keeps every point inside.
    /// </summary>
    public static (double Degrees, double Center) LargestGap(IReadOnlyList<(double Sin, double Cos)> points, double centreSin = 0, double centreCos = 0, bool innerFilter = true)
    {
        var angles = points
            .Where(point =>
            {
                double radius = Math.Sqrt(point.Sin * point.Sin + point.Cos * point.Cos);
                return innerFilter ? Math.Abs(radius - 1) < OnCircleTolerance : radius < 1 + OutsideTolerance;
            })
            .Select(point => Math.Atan2(point.Sin - centreSin, point.Cos - centreCos))
            .ToList();
        if (angles.Count < 2) return (0, 0);

        angles.Sort();
        double bestGap = angles[0] + 2 * Math.PI - angles[^1], bestStart = angles[^1];
        for (int index = 1; index < angles.Count; index++)
        {
            double gap = angles[index] - angles[index - 1];
            if (gap > bestGap) (bestGap, bestStart) = (gap, angles[index - 1]);
        }
        double center = bestStart + bestGap / 2;
        if (center > Math.PI) center -= 2 * Math.PI;
        return (bestGap * 180 / Math.PI, center);
    }

    /// <summary>
    /// From the sensor angles seen while capturing the range: put the gap in the largest stretch the finger never
    /// reached and return the captured extents (min, max) in the new measurement. Null if the circle isn't fitted.
    /// </summary>
    public static (float Min, float Max)? ApplyCapturedTravel(int finger, RawSensorSettings settings, IReadOnlyList<double> capturedAngles)
    {
        settings.EnsureSize();
        if (capturedAngles.Count < 10) return null;

        var sorted = capturedAngles.OrderBy(angle => angle).ToList();
        double bestGap = sorted[0] + 2 * Math.PI - sorted[^1], bestStart = sorted[^1];
        for (int index = 1; index < sorted.Count; index++)
        {
            double gap = sorted[index] - sorted[index - 1];
            if (gap > bestGap) (bestGap, bestStart) = (gap, sorted[index - 1]);
        }

        if (bestGap * 180 / Math.PI < MinimumGapDegrees)
        {
            // the finger went all the way round: no gap exists, so it has to count turns (using the glove's fast count)
            settings.WrapAngle[finger] = null;
            settings.OpenAngle[finger] = null;
            settings.ClosedAngle[finger] = null;
            return null;
        }
        double middle = bestStart + bestGap / 2;
        settings.WrapAngle[finger] = Math.Atan2(Math.Sin(middle), Math.Cos(middle));

        // a new range replaces any old set points (they belong to the old measurement)
        settings.OpenAngle[finger] = null;
        settings.ClosedAngle[finger] = null;

        var curls = capturedAngles.Select(angle => CurlFromGap(angle, settings.WrapAngle[finger]!.Value)).ToList();
        return (curls.Min(), curls.Max());
    }

    private static float CurlFromGap(double angle, double wrap)
    {
        double fromGap = angle - wrap;
        fromGap -= 2 * Math.PI * Math.Floor(fromGap / (2 * Math.PI));
        return (float)(fromGap / (2 * Math.PI));
    }

    /// <summary>Circular mean of the sensor angle over the most recent samples (null if the circle isn't known).</summary>
    public double? CurrentAngle(int finger, RawSensorSettings settings, int sampleCount = 15)
    {
        settings.EnsureSize();
        if (settings.SinMax[finger] <= settings.SinMin[finger] || settings.CosMax[finger] <= settings.CosMin[finger]) return null;
        var recent = GetRecentSamples(finger, sampleCount);
        if (recent.Length == 0) return null;
        double sumSin = 0, sumCos = 0;
        foreach (var (sin, cos) in recent)
        {
            double angle = SensorAngle(finger, settings, sin, cos);
            sumSin += Math.Sin(angle);
            sumCos += Math.Cos(angle);
        }

        return Math.Atan2(sumSin, sumCos);
    }

    /// <summary>
    /// With open and closed angles known: the travel arc is the way round between them that the finger actually
    /// passes through (more recorded samples), the gap is the rest, and measuring starts from the gap's middle.
    /// Returns (curl at open, curl at closed) in the new measurement, or null if not possible yet.
    /// </summary>
    public (float Open, float Closed)? ApplyEndpoints(int finger, RawSensorSettings settings)
    {
        settings.EnsureSize();
        if (settings.OpenAngle[finger] is not { } open || settings.ClosedAngle[finger] is not { } closed) return null;

        double Wrap(double angle) => angle - 2 * Math.PI * Math.Floor(angle / (2 * Math.PI));
        double counterClockwiseSpan = Wrap(closed - open); // open -> closed going counter-clockwise
        if (counterClockwiseSpan < 0.05 || counterClockwiseSpan > 2 * Math.PI - 0.05) return null; // same pose twice

        int inCounterClockwise = 0, inClockwise = 0;
        foreach (var (sin, cos) in GetRecentSamples(finger, FitBufferSize))
        {
            double angle = SensorAngle(finger, settings, sin, cos);
            if (Wrap(angle - open) <= counterClockwiseSpan) inCounterClockwise++;
            else inClockwise++;
        }

        // gap = the arc the finger doesn't use; measuring starts halfway round it
        double gapMiddle = inCounterClockwise >= inClockwise
            ? closed + (2 * Math.PI - counterClockwiseSpan) / 2 // travel open->closed counter-clockwise: gap runs on from closed back to open
            : open + counterClockwiseSpan / 2;                 // travel went the other way: the counter-clockwise arc is the gap
        settings.WrapAngle[finger] = Math.Atan2(Math.Sin(gapMiddle), Math.Cos(gapMiddle));

        float CurlAt(double angle) => (float)(Wrap(angle - settings.WrapAngle[finger]!.Value) / (2 * Math.PI));
        Array.Clear(_hasLastGood);
        return (CurlAt(open), CurlAt(closed));
    }

    public static void ResetSensorRange(RawSensorSettings settings)
    {
        settings.EnsureSize();
        Array.Fill(settings.WrapAngle, null);
        Array.Fill(settings.OpenAngle, null);
        Array.Fill(settings.ClosedAngle, null);
        Array.Fill(settings.Phase, 0);
        Array.Fill(settings.TurnCentreSin, null);
        Array.Fill(settings.TurnCentreCos, null);
        Array.Fill(settings.SinMin, int.MaxValue);
        Array.Fill(settings.SinMax, int.MinValue);
        Array.Fill(settings.CosMin, int.MaxValue);
        Array.Fill(settings.CosMax, int.MinValue);
    }

    private static double Scale(double value, int min, int max) => (value - min) / (max - min) * 2.0 - 1.0;

    /// <summary>A reading as a point on the unit circle: centre and swing from the fitted range, tilt removed.</summary>
    private static (double Sin, double Cos) UnitCircle(int finger, RawSensorSettings settings, double sin, double cos) =>
        SensorEllipseFit.ToUnitCircle(Scale(sin, settings.SinMin[finger], settings.SinMax[finger]), Scale(cos, settings.CosMin[finger], settings.CosMax[finger]), settings.Phase[finger]);

    /// <summary>
    /// A reading's angle around the finger's turn centre: the deepest point inside the loop if one was found, else the
    /// fitted centre.
    /// </summary>
    private static double SensorAngle(int finger, RawSensorSettings settings, double sin, double cos)
    {
        var point = UnitCircle(finger, settings, sin, cos);
        return Math.Atan2(point.Sin - (settings.TurnCentreSin[finger] ?? 0), point.Cos - (settings.TurnCentreCos[finger] ?? 0));
    }

    // readings in (at least `slicesNeeded` of) every 30° slice around the centre, near the circle or in a dent: the
    // finger turns all the way round it. A fast close can jump a slice between two packets, so the turn-centre search
    // allows two missing; a point outside the loop sees it within about half a circle (6-7 slices).
    private static bool GoesAllTheWayRound(IReadOnlyList<(double Sin, double Cos)> points, double centreSin = 0, double centreCos = 0, int slicesNeeded = 12)
    {
        var seen = new bool[12];
        int count = 0;
        foreach (var (sin, cos) in points)
        {
            if (Math.Sqrt(sin * sin + cos * cos) > 1 + OutsideTolerance) continue;
            int bin = Math.Clamp((int)((Math.Atan2(sin - centreSin, cos - centreCos) + Math.PI) / (2 * Math.PI) * 12), 0, 11);
            if (!seen[bin] && ++count >= slicesNeeded) return true;
            seen[bin] = true;
        }

        return false;
    }

    /// <summary>
    /// The point inside the loop furthest from every reading (searched on a grid around the fitted centre, among points
    /// the readings go all the way round), and that distance. Turns are counted around it: the loop has to come within that distance of it to cause a miscount.
    /// </summary>
    private static (double Sin, double Cos, double Clearance) DeepestPoint(IReadOnlyList<(double Sin, double Cos)> points)
    {
        int stride = Math.Max(1, points.Count / 1500);
        var used = points.Where((point, index) => index % stride == 0 && Math.Sqrt(point.Sin * point.Sin + point.Cos * point.Cos) <= 1 + OutsideTolerance).ToList();
        double bestSin = 0, bestCos = 0, bestClearance = -1;
        for (double candidateSin = -0.6; candidateSin <= 0.6001; candidateSin += 0.05)
        {
            for (double candidateCos = -0.6; candidateCos <= 0.6001; candidateCos += 0.05)
            {
                double clearance = double.MaxValue;
                foreach (var (sin, cos) in used)
                {
                    double distance = (sin - candidateSin) * (sin - candidateSin) + (cos - candidateCos) * (cos - candidateCos);
                    if (distance < clearance) clearance = distance;
                    if (clearance <= bestClearance) break;
                }

                // only points the readings go all the way round: outside the loop, away from sparse readings, can be
                // just as far from everything
                if (clearance > bestClearance && GoesAllTheWayRound(used, candidateSin, candidateCos, slicesNeeded: 10))
                    (bestSin, bestCos, bestClearance) = (candidateSin, candidateCos, clearance);
            }
        }

        return (bestSin, bestCos, Math.Sqrt(Math.Max(0, bestClearance)));
    }

    private static int Median(Queue<int> window, int value, int size)
    {
        size = Math.Clamp(size, 1, 31);
        window.Enqueue(value);
        while (window.Count > size) window.Dequeue();
        if (window.Count == 1) return value;
        var sorted = window.ToArray();
        Array.Sort(sorted);
        return sorted[sorted.Length / 2];
    }
}
