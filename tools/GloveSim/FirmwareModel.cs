namespace GloveSim;

/// <summary>
/// Line-for-line C# copy of the 4.1-katzmod firmware's flexion path (input.ino sinCosMix + getFingerPositions)
/// with its integer maths: INTERFILTER_ALL median(10) on sin/cos, continuous sin/cos range learning (unless a
/// saved range is loaded), atan2, unwrap, ×ANALOG_MAX, median(20), boot calibration over CALIBRATION_LOOPS, mapWide.
/// </summary>
public sealed class FirmwareModel
{
    private const int AnalogMax = 4095;
    private const int CalibrationLoops = 3000;

    private readonly RunningMedian[] _sinFilter;
    private readonly RunningMedian[] _cosFilter;
    private readonly RunningMedian[] _fingerFilter = Enumerable.Range(0, 5).Select(_ => new RunningMedian(20)).ToArray();

    private readonly int[] _sinMin = Enumerable.Repeat(AnalogMax, 5).ToArray();
    private readonly int[] _sinMax = new int[5];
    private readonly int[] _cosMin = Enumerable.Repeat(AnalogMax, 5).ToArray();
    private readonly int[] _cosMax = new int[5];
    private readonly bool _savedSensorRange;

    private readonly double[] _previousAngle = new double[5];
    private readonly bool[] _previousAngleValid = new bool[5];
    private readonly int[] _totalOffset = new int[5];

    private readonly long[] _minFinger = Enumerable.Repeat((long)AnalogMax, 5).ToArray();
    private readonly long[] _maxFinger = new long[5];
    private int _loops;

    public int[] FingerPosition { get; } = new int[5];

    // lastTotalCentiTurns: the firmware's unwrapped count, sent in raw packets as (xU)
    public int[] TotalCentiTurns { get; } = new int[5];

    public FirmwareModel((int SinMin, int SinMax, int CosMin, int CosMax)? savedSensorRange, int interfilterSamples = 10)
    {
        _sinFilter = Enumerable.Range(0, 5).Select(_ => new RunningMedian(interfilterSamples)).ToArray();
        _cosFilter = Enumerable.Range(0, 5).Select(_ => new RunningMedian(interfilterSamples)).ToArray();
        if (savedSensorRange is { } range)
        {
            _savedSensorRange = true;
            Array.Fill(_sinMin, range.SinMin);
            Array.Fill(_sinMax, range.SinMax);
            Array.Fill(_cosMin, range.CosMin);
            Array.Fill(_cosMax, range.CosMax);
        }
    }

    /// <summary>One pass of the input task with this loop's raw sin/cos reads.</summary>
    public void Loop(int[] sinRaw, int[] cosRaw)
    {
        bool calibrating = _loops < CalibrationLoops;
        _loops++;

        for (int finger = 0; finger < 5; finger++)
        {
            long mixed = SinCosMix(sinRaw[finger], cosRaw[finger], finger);
            _fingerFilter[finger].Add(mixed);
            long raw = (long)_fingerFilter[finger].GetMedian();

            if (calibrating)
            {
                if (raw > _maxFinger[finger]) _maxFinger[finger] = raw;
                if (raw < _minFinger[finger]) _minFinger[finger] = raw;
            }

            long position = _minFinger[finger] != _maxFinger[finger] ? MapWide(raw, _minFinger[finger], _maxFinger[finger], 0, AnalogMax) : AnalogMax / 2;
            FingerPosition[finger] = (int)Math.Clamp(position, 0, AnalogMax);
        }
    }

    private long SinCosMix(int sinRawInput, int cosRawInput, int finger)
    {
        _sinFilter[finger].Add(sinRawInput);
        _cosFilter[finger].Add(cosRawInput);
        int sinCalibrated = (int)_sinFilter[finger].GetMedian();
        int cosCalibrated = (int)_cosFilter[finger].GetMedian();
        int sinRaw = sinCalibrated; // INTERFILTER_ALL
        int cosRaw = cosCalibrated;

        if (!_savedSensorRange)
        {
            _sinMin[finger] = Math.Min(sinCalibrated, _sinMin[finger]);
            _sinMax[finger] = Math.Max(sinCalibrated, _sinMax[finger]);
            _cosMin[finger] = Math.Min(cosCalibrated, _cosMin[finger]);
            _cosMax[finger] = Math.Max(cosCalibrated, _cosMax[finger]);
        }

        int sinScaled = (int)ArduinoMap(sinRaw, _sinMin[finger], _sinMax[finger], -AnalogMax, AnalogMax);
        int cosScaled = (int)ArduinoMap(cosRaw, _cosMin[finger], _cosMax[finger], -AnalogMax, AnalogMax);

        double angle = Math.Atan2(sinScaled, cosScaled);
        if (_previousAngleValid[finger])
        {
            double delta = angle - _previousAngle[finger];
            if (delta > Math.PI) _totalOffset[finger]--;
            else if (delta < -Math.PI) _totalOffset[finger]++;
        }

        _previousAngle[finger] = angle;
        _previousAngleValid[finger] = true;
        double totalAngle = angle + 2 * Math.PI * _totalOffset[finger];
        TotalCentiTurns[finger] = (int)(totalAngle / (2 * Math.PI) * 100);
        return (int)(totalAngle * AnalogMax);
    }

    // ESP32 Arduino core map(): 32-bit long maths, returns -1 for an empty input range
    private static long ArduinoMap(long x, long inMin, long inMax, long outMin, long outMax)
    {
        long run = inMax - inMin;
        if (run == 0) return -1;
        return (int)((int)(x - inMin) * (int)(outMax - outMin)) / run + outMin;
    }

    private static long MapWide(long x, long inMin, long inMax, long outMin, long outMax) => (x - inMin) * (outMax - outMin) / (inMax - inMin) + outMin;

    /// <summary>RunningMedian library behaviour: average of the middle two for even counts.</summary>
    private sealed class RunningMedian(int size)
    {
        private readonly Queue<double> _values = new();

        public void Add(double value)
        {
            _values.Enqueue(value);
            if (_values.Count > size) _values.Dequeue();
        }

        public double GetMedian()
        {
            var sorted = _values.OrderBy(value => value).ToArray();
            int count = sorted.Length;
            return count % 2 == 1 ? sorted[count / 2] : (sorted[count / 2] + sorted[count / 2 - 1]) / 2.0;
        }
    }
}
