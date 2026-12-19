using OpenGlovesHelper.Core.Settings;

namespace OpenGlovesHelper.Core.Processing;

/// <summary>Per-channel filter state. Rebuilds itself when the channel's filter settings change.</summary>
public sealed class ChannelFilter
{
    private FilterType _type = FilterType.None;
    private int _medianWindow;

    private bool _initialised;
    private float _value;

    // one euro
    private float _derivative;
    private long _lastTicks;

    // median
    private readonly Queue<float> _window = new();

    public float Apply(float input, ChannelSettings settings, long timestampTicks)
    {
        if (settings.Filter != _type || (settings.Filter == FilterType.Median && settings.MedianWindow != _medianWindow)) Reset(settings);

        switch (_type)
        {
            case FilterType.Smoothing:
            {
                float strength = Math.Clamp(settings.SmoothingStrength, 0f, 0.99f);
                _value = _initialised ? _value + (1f - strength) * (input - _value) : input;
                _initialised = true;
                return _value;
            }

            case FilterType.OneEuro:
                return OneEuro(input, settings, timestampTicks);

            case FilterType.Median:
            {
                _window.Enqueue(input);
                while (_window.Count > _medianWindow) _window.Dequeue();
                var sorted = _window.ToArray();
                Array.Sort(sorted);
                return sorted[sorted.Length / 2];
            }

            default:
                return input;
        }
    }

    private float OneEuro(float input, ChannelSettings settings, long timestampTicks)
    {
        if (!_initialised)
        {
            _initialised = true;
            _value = input;
            _derivative = 0f;
            _lastTicks = timestampTicks;
            return input;
        }

        float deltaSeconds = Math.Max((timestampTicks - _lastTicks) / (float)TimeSpan.TicksPerSecond, 1e-4f);
        _lastTicks = timestampTicks;

        float rawDerivative = (input - _value) / deltaSeconds;
        _derivative += Alpha(1f, deltaSeconds) * (rawDerivative - _derivative);

        float cutoff = Math.Max(0.01f, settings.OneEuroMinCutoff) + Math.Max(0f, settings.OneEuroBeta) * Math.Abs(_derivative);
        _value += Alpha(cutoff, deltaSeconds) * (input - _value);
        return _value;
    }

    private static float Alpha(float cutoffHz, float deltaSeconds)
    {
        float tau = 1f / (2f * MathF.PI * cutoffHz);
        return 1f / (1f + tau / deltaSeconds);
    }

    private void Reset(ChannelSettings settings)
    {
        _type = settings.Filter;
        _medianWindow = Math.Clamp(settings.MedianWindow | 1, 1, 31); // odd sizes only
        _initialised = false;
        _window.Clear();
    }
}
