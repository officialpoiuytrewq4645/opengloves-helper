namespace GloveSim;

/// <summary>
/// Physical setup per finger: a short bar magnet (5 tiny cylinder magnets end to end) spins flat like a compass
/// needle; two SS49E Hall sensors sit below it at 90° to each other. On the spin axis the field just rotates with
/// the magnet, so each sensor sees a pure cos(magnet angle − sensor direction). The sensors can't both sit exactly
/// on the axis, and a short magnet's field changes fast with distance, so off-axis placement adds harmonic
/// distortion (ThirdHarmonic) and an offset. A third sensor reads splay (not modelled for accuracy here).
/// Readings go through a CD74HC4067 mux into one ESP32 ADC pin.
/// </summary>
public sealed record HardwareConfig
{
    public string Name { get; init; } = "baseline";

    public double TurnsPerStroke { get; init; } = 3.0;          // magnet turns from open hand to fist
    public double MagnetFieldGauss { get; init; } = 250;        // peak axial field at the sensors
    public double SupplyVolts { get; init; } = 5.0;             // Hall sensor supply
    public double SensorPlacementErrorDegrees { get; init; } = 5; // cos sensor not exactly 90° from sin
    public double SensorGainMismatch { get; init; } = 0.10;     // cos sensor sees this much more field
    public double SensorOffsetGauss { get; init; } = 15;        // stray field / sensor zero error
    public double ThirdHarmonic { get; init; } = 0.03;          // field shape isn't a perfect sinusoid
    public double NeighbourCrosstalk { get; init; } = 0.04;     // neighbouring fingers' magnets leaking in
    public double MuxDelayMicroseconds { get; init; } = 30;     // MULTIPLEXER_DELAY
    public double MuxSettleTauMicroseconds { get; init; } = 5;  // how fast the ADC input forgets the previous channel
    public double AdcNoiseLsb { get; init; } = 6;               // ESP32 ADC noise (1 sigma)
    public double GlitchProbability { get; init; }              // per read: a wild value (bad contact, mux glitch)
    public int FirmwareInterfilterSamples { get; init; } = 10;  // INTERFILTER_SAMPLES (median on sin/cos)
    public double PacketPeriodMilliseconds { get; init; } = 8;  // normal packets at 115200 baud
    public double RawPacketPeriodMilliseconds { get; init; } = 16; // raw packets (~190 chars with turn counts) at 115200 baud

    // firmware task loop: 15 mux reads (delay + ~25µs conversion each) + overhead
    public double LoopPeriodMicroseconds => 15 * (MuxDelayMicroseconds + 25) + 100;

    public override string ToString() => Name;
}

public sealed class HardwareModel
{
    private const int FingerCount = 5;
    private readonly HardwareConfig _config;
    private readonly Random _random;
    private double _previousVolts;

    public HardwareModel(HardwareConfig config, int seed)
    {
        _config = config;
        _random = new Random(seed);
        _previousVolts = config.SupplyVolts / 2;
    }

    public static double MagnetAngle(HardwareConfig config, double curl) => curl * config.TurnsPerStroke * 2 * Math.PI;

    /// <summary>Axial field (gauss) at one sensor. sensorIsCos selects the 0° sensor, otherwise the 90° one.</summary>
    public static double Field(HardwareConfig config, double magnetAngle, bool sensorIsCos, double neighbourAngleA, double neighbourAngleB)
    {
        double position = sensorIsCos ? config.SensorPlacementErrorDegrees * Math.PI / 180 : Math.PI / 2;
        double relative = magnetAngle - position;
        double shape = Math.Cos(relative) + config.ThirdHarmonic * Math.Cos(3 * relative);
        double gain = sensorIsCos ? 1 + config.SensorGainMismatch : 1;
        double neighbours = config.NeighbourCrosstalk * (Math.Cos(neighbourAngleA - position) + Math.Cos(neighbourAngleB - position)) / 2;
        return config.MagnetFieldGauss * (gain * shape + neighbours) + config.SensorOffsetGauss;
    }

    /// <summary>SS49E output: ratiometric, ~1.4 mV/G at 5 V, centred on Vcc/2, limited to its output swing.</summary>
    public static double SensorVolts(HardwareConfig config, double gauss)
    {
        double sensitivity = 0.0014 * config.SupplyVolts / 5.0;
        double volts = config.SupplyVolts / 2 + sensitivity * gauss;
        return Math.Clamp(volts, 0.172 * config.SupplyVolts, 0.842 * config.SupplyVolts);
    }

    /// <summary>ESP32 ADC at 11 dB: ~0.14 V reads 0, roughly linear to ~2.45 V, then compresses and saturates.</summary>
    public static double AdcCode(double volts)
    {
        volts = Math.Min(volts, 3.3 + 0.3); // mux runs at 3.3 V: higher inputs are clamped by its protection
        const double zeroVolts = 0.14;
        const double linearEndVolts = 2.45;
        const double codesPerVolt = 4095 / (3.1 - zeroVolts);
        if (volts <= zeroVolts) return 0;
        double code = volts <= linearEndVolts
            ? (volts - zeroVolts) * codesPerVolt
            : (linearEndVolts - zeroVolts) * codesPerVolt + (volts - linearEndVolts) * codesPerVolt * 0.55;
        return Math.Min(code, 4095);
    }

    /// <summary>One mux read: settling carry-over from the previous channel, ADC noise, optional glitch.</summary>
    public int Read(double sensorVolts)
    {
        double carry = Math.Exp(-_config.MuxDelayMicroseconds / _config.MuxSettleTauMicroseconds);
        double volts = sensorVolts + (_previousVolts - sensorVolts) * carry;
        _previousVolts = sensorVolts;

        double code = AdcCode(volts) + Gaussian() * _config.AdcNoiseLsb;
        if (_config.GlitchProbability > 0 && _random.NextDouble() < _config.GlitchProbability) code = _random.Next(2) == 0 ? 0 : 4095;
        return (int)Math.Clamp(Math.Round(code), 0, 4095);
    }

    /// <summary>A splay read (constant mid-scale here; keeps the mux carry-over realistic).</summary>
    public int ReadSplay() => Read(_config.SupplyVolts / 2);

    private double Gaussian()
    {
        double u1 = 1.0 - _random.NextDouble();
        double u2 = _random.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    /// <summary>Noise-free min/max ADC code each sensor reaches over a full turn (what a saved calibration holds).</summary>
    public static (int SinMin, int SinMax, int CosMin, int CosMax) IdealRange(HardwareConfig config)
    {
        double sinMin = double.MaxValue, sinMax = double.MinValue, cosMin = double.MaxValue, cosMax = double.MinValue;
        for (int step = 0; step < 720; step++)
        {
            double angle = step * Math.PI / 360;
            double sin = AdcCode(SensorVolts(config, Field(config, angle, false, angle, angle)));
            double cos = AdcCode(SensorVolts(config, Field(config, angle, true, angle, angle)));
            sinMin = Math.Min(sinMin, sin);
            sinMax = Math.Max(sinMax, sin);
            cosMin = Math.Min(cosMin, cos);
            cosMax = Math.Max(cosMax, cos);
        }

        return ((int)sinMin, (int)sinMax, (int)cosMin, (int)cosMax);
    }

    public int FingerCountValue => FingerCount;
}
