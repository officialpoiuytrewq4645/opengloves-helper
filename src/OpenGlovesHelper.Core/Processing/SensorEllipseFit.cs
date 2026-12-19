namespace OpenGlovesHelper.Core.Processing;

/// <summary>
/// Finds each sensor's centre and swing (and the tilt between the two) from (sin, cos) samples by least-squares
/// ellipse fitting. Upright form A·s² + B·c² + C·s + D·c = 1, or the general (tilted) one when it's needed. Unlike min/max it works when the magnet only covers part of a turn per stroke,
/// because the curvature of the arc that is seen still pins down the centre.
/// </summary>
public static class SensorEllipseFit
{
    /// <param name="Phase">
    /// How far the two channels are from a true 90° pair (radians). Sensors that aren't exactly a quarter turn apart in
    /// the field trace a tilted ellipse: cos = cos θ, sin = sin(θ + Phase). 0 = upright ellipse.
    /// </param>
    public sealed record Result(double SinCenter, double SinRadius, double CosCenter, double CosRadius, double Phase = 0);

    // below this the tilt is treated as noise and the upright fit is kept
    private const double MinimumPhase = 5 * Math.PI / 180;

    /// <summary>
    /// Tilted fit when the samples go all the way round and the tilt is real, else the upright one. A tilted ellipse
    /// needs the whole loop to pin down; on a partial arc the extra freedom just fits noise.
    /// </summary>
    public static Result? Fit(IReadOnlyList<(double Sin, double Cos)> samples)
    {
        var upright = FitUpright(samples);
        var tilted = FitTilted(samples);
        if (tilted == null || Math.Abs(tilted.Phase) < MinimumPhase || !CoversFullTurn(samples, tilted)) return upright;
        return tilted;
    }

    /// <summary>Sensor reading -> point on the unit circle (centre, swing and tilt removed).</summary>
    public static (double Sin, double Cos) ToUnitCircle(double sinScaled, double cosScaled, double phase)
    {
        if (phase == 0) return (sinScaled, cosScaled);
        return ((sinScaled - cosScaled * Math.Sin(phase)) / Math.Cos(phase), cosScaled);
    }

    private static bool CoversFullTurn(IReadOnlyList<(double Sin, double Cos)> samples, Result fit)
    {
        var covered = new bool[36];
        foreach (var (sinValue, cosValue) in samples)
        {
            var point = ToUnitCircle((sinValue - fit.SinCenter) / fit.SinRadius, (cosValue - fit.CosCenter) / fit.CosRadius, fit.Phase);
            double angle = Math.Atan2(point.Sin, point.Cos);
            covered[Math.Clamp((int)((angle + Math.PI) / (2 * Math.PI) * 36), 0, 35)] = true;
        }

        return covered.Count(value => value) >= 33;
    }

    // general conic A·s² + B·s·c + C·c² + D·s + E·c = 1
    private static Result? FitTilted(IReadOnlyList<(double Sin, double Cos)> samples)
    {
        if (samples.Count < 20) return null;
        double sinMean = samples.Average(sample => sample.Sin), cosMean = samples.Average(sample => sample.Cos);
        double scale = Math.Max(1, samples.Max(sample => Math.Max(Math.Abs(sample.Sin - sinMean), Math.Abs(sample.Cos - cosMean))));

        var normal = new double[5, 5];
        var right = new double[5];
        foreach (var (sinValue, cosValue) in samples)
        {
            double s = (sinValue - sinMean) / scale, c = (cosValue - cosMean) / scale;
            double[] row = [s * s, s * c, c * c, s, c];
            for (int i = 0; i < 5; i++)
            {
                right[i] += row[i];
                for (int j = 0; j < 5; j++) normal[i, j] += row[i] * row[j];
            }
        }

        var solution = Solve(normal, right);
        if (solution == null) return null;
        double a = solution[0], b = solution[1], c2 = solution[2], d = solution[3], e = solution[4];
        double determinant = 4 * a * c2 - b * b;
        if (determinant <= 0) return null; // not an ellipse

        // centre: where the gradient is zero
        double sinCenter = (b * e - 2 * c2 * d) / determinant;
        double cosCenter = (b * d - 2 * a * e) / determinant;
        double constant = 1 - (d * sinCenter + e * cosCenter) / 2;
        if (constant * a <= 0) return null;
        if (a < 0) (a, b, c2, constant) = (-a, -b, -c2, -constant);

        // half-widths of the bounding box = each sensor's swing; the cross term = the tilt
        double sinRadius = Math.Sqrt(4 * c2 * constant / determinant), cosRadius = Math.Sqrt(4 * a * constant / determinant);
        double sinPhase = Math.Clamp(-b / (2 * Math.Sqrt(a * c2)), -0.95, 0.95);
        var result = new Result(sinMean + sinCenter * scale, sinRadius * scale, cosMean + cosCenter * scale, cosRadius * scale, Math.Asin(sinPhase));

        double spread = Math.Max(samples.Max(sample => sample.Sin) - samples.Min(sample => sample.Sin), samples.Max(sample => sample.Cos) - samples.Min(sample => sample.Cos));
        if (result.SinRadius > 4 * spread || result.CosRadius > 4 * spread) return null;
        return result;
    }

    private static Result? FitUpright(IReadOnlyList<(double Sin, double Cos)> samples)
    {
        if (samples.Count < 20) return null;

        // shift/scale first so the normal equations are well conditioned
        double sinMean = samples.Average(sample => sample.Sin), cosMean = samples.Average(sample => sample.Cos);
        double scale = Math.Max(1, samples.Max(sample => Math.Max(Math.Abs(sample.Sin - sinMean), Math.Abs(sample.Cos - cosMean))));

        var normal = new double[4, 4];
        var right = new double[4];
        foreach (var (sinValue, cosValue) in samples)
        {
            double s = (sinValue - sinMean) / scale, c = (cosValue - cosMean) / scale;
            double[] row = [s * s, c * c, s, c];
            for (int i = 0; i < 4; i++)
            {
                right[i] += row[i];
                for (int j = 0; j < 4; j++) normal[i, j] += row[i] * row[j];
            }
        }

        var solution = Solve(normal, right);
        if (solution == null) return null;
        double a = solution[0], b = solution[1], cTerm = solution[2], dTerm = solution[3];
        if (a <= 0 || b <= 0) return null; // not an ellipse (e.g. the samples are a straight line)

        double sinCenter = -cTerm / (2 * a), cosCenter = -dTerm / (2 * b);
        double constant = 1 + cTerm * cTerm / (4 * a) + dTerm * dTerm / (4 * b);
        if (constant <= 0) return null;

        double sinRadius = Math.Sqrt(constant / a), cosRadius = Math.Sqrt(constant / b);
        var result = new Result(sinMean + sinCenter * scale, sinRadius * scale, cosMean + cosCenter * scale, cosRadius * scale);

        // reject wild fits (nearly straight arcs can put the centre far away)
        double spread = Math.Max(samples.Max(sample => sample.Sin) - samples.Min(sample => sample.Sin), samples.Max(sample => sample.Cos) - samples.Min(sample => sample.Cos));
        if (result.SinRadius > 4 * spread || result.CosRadius > 4 * spread) return null;
        return result;
    }

    private static double[]? Solve(double[,] matrix, double[] vector)
    {
        int size = vector.Length;
        var augmented = new double[size, size + 1];
        for (int i = 0; i < size; i++)
        {
            for (int j = 0; j < size; j++) augmented[i, j] = matrix[i, j];
            augmented[i, size] = vector[i];
        }

        for (int column = 0; column < size; column++)
        {
            int pivot = column;
            for (int row = column + 1; row < size; row++)
                if (Math.Abs(augmented[row, column]) > Math.Abs(augmented[pivot, column])) pivot = row;
            if (Math.Abs(augmented[pivot, column]) < 1e-12) return null;

            for (int j = 0; j <= size; j++) (augmented[column, j], augmented[pivot, j]) = (augmented[pivot, j], augmented[column, j]);

            for (int row = 0; row < size; row++)
            {
                if (row == column) continue;
                double factor = augmented[row, column] / augmented[column, column];
                for (int j = column; j <= size; j++) augmented[row, j] -= factor * augmented[column, j];
            }
        }

        var result = new double[size];
        for (int i = 0; i < size; i++) result[i] = augmented[i, size] / augmented[i, i];
        return result;
    }
}
