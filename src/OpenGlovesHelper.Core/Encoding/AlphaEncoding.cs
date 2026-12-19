using System.Globalization;
using System.Text;
using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Protocol;

namespace OpenGlovesHelper.Core.Encoding;

/// <summary>
/// The lucidgloves "alpha" text encoding: one line per packet, e.g. "A512B1023C0D0E0F2048G2048P0HIJ(AB)2000\n".
/// Port of the driver's AlphaEncodingService, but it keeps unknown keys so non-standard inputs can be mapped.
/// </summary>
public static class AlphaEncoding
{
    private const string KeyCharacters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ()";

    private static readonly string[] CurlKeys = ["A", "B", "C", "D", "E"];
    private static readonly string[] SplayKeys = ["(AB)", "(BB)", "(CB)", "(DB)", "(EB)"];
    private static readonly string[] JointLetters = ["A", "B", "C", "D"];

    public static readonly IReadOnlyDictionary<string, GloveButtons> StandardButtonKeys = new Dictionary<string, GloveButtons>
    {
        ["H"] = GloveButtons.JoystickClick,
        ["I"] = GloveButtons.TriggerClick,
        ["J"] = GloveButtons.AClick,
        ["K"] = GloveButtons.BClick,
        ["L"] = GloveButtons.Grab,
        ["M"] = GloveButtons.Pinch,
        ["N"] = GloveButtons.Menu,
        ["O"] = GloveButtons.Calibrate,
    };

    public static readonly HashSet<string> StandardAnalogKeys = BuildStandardAnalogKeys();

    private static HashSet<string> BuildStandardAnalogKeys()
    {
        var keys = new HashSet<string>(CurlKeys) { "F", "G", "P" };
        foreach (var key in SplayKeys) keys.Add(key);
        for (int finger = 0; finger < 5; finger++)
            foreach (var joint in JointLetters)
                keys.Add($"({CurlKeys[finger]}A{joint})");
        return keys;
    }

    /// <summary>Splits a line into key → raw value. Valueless keys (buttons) get value 1.</summary>
    public static Dictionary<string, int> ParseToMap(string line)
    {
        var result = new Dictionary<string, int>();
        int i = 0;

        while (i < line.Length)
        {
            string key;
            if (line[i] == '(')
            {
                int start = i;
                while (i < line.Length && KeyCharacters.Contains(line[i]))
                {
                    i++;
                    if (line[i - 1] == ')') break;
                }
                key = line[start..i];
            }
            else if (KeyCharacters.Contains(line[i]))
            {
                key = line[i].ToString();
                i++;
            }
            else
            {
                i++;
                continue;
            }

            int valueStart = i;
            if (i < line.Length && line[i] == '-') i++;
            while (i < line.Length && char.IsAsciiDigit(line[i])) i++;

            var valueText = line[valueStart..i];
            int value = 1;
            if (valueText.Length > 0 && valueText != "-")
                int.TryParse(valueText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);

            result[key] = value;
        }

        return result;
    }

    /// <summary>
    /// Decodes a peripheral packet. Returns false for empty/info packets (info packets start with "Z").
    /// </summary>
    public static bool TryDecode(string line, int maxAnalogValue, out GloveFrame frame)
    {
        frame = new GloveFrame();
        var map = ParseToMap(line);
        if (map.Count == 0 || map.ContainsKey("Z")) return false;

        float max = Math.Max(1, maxAnalogValue);
        foreach (var pair in map) frame.RawValues[pair.Key] = pair.Value;

        bool any = false;

        for (int finger = 0; finger < 5; finger++)
        {
            if (map.TryGetValue(CurlKeys[finger], out int curl))
            {
                frame.Curl[finger] = curl / max;
                any = true;
            }

            if (map.TryGetValue(SplayKeys[finger], out int splay))
            {
                frame.Splay[finger] = (splay / max - 0.5f) * 2f;
                frame.HasSplay = true;
                any = true;
            }
        }

        frame.FillJointsFromCurl();
        for (int finger = 0; finger < 5; finger++)
        {
            for (int joint = 0; joint < 4; joint++)
            {
                if (map.TryGetValue($"({CurlKeys[finger]}A{JointLetters[joint]})", out int jointValue))
                {
                    frame.Joints[finger * 4 + joint] = jointValue / max;
                    frame.HasJointData = true;
                    any = true;
                }
            }
        }

        if (map.TryGetValue("F", out int joystickX)) { frame.JoystickX = 2f * joystickX / max - 1f; any = true; }
        if (map.TryGetValue("G", out int joystickY)) { frame.JoystickY = 2f * joystickY / max - 1f; any = true; }
        if (map.TryGetValue("P", out int trigger)) { frame.Trigger = trigger / max; any = true; }

        foreach (var (key, button) in StandardButtonKeys)
        {
            if (map.ContainsKey(key))
            {
                frame.Buttons |= button;
                any = true;
            }
        }

        return any;
    }

    public static string EncodeForceFeedback(ReadOnlySpan<short> values) =>
        string.Create(CultureInfo.InvariantCulture, $"A{values[0]}B{values[1]}C{values[2]}D{values[3]}E{values[4]}\n");

    public static string EncodeHaptic(float frequency, float durationSeconds, float amplitude) =>
        string.Create(CultureInfo.InvariantCulture, $"F{frequency:F2}G{durationSeconds:F2}H{amplitude:F2}\n");

    /// <summary>Builds an alpha line from a frame (used by the simulator and tests).</summary>
    public static string Encode(GloveFrame frame, int maxAnalogValue)
    {
        var builder = new StringBuilder();
        for (int finger = 0; finger < 5; finger++)
            builder.Append(CurlKeys[finger]).Append((int)MathF.Round(Math.Clamp(frame.Curl[finger], 0f, 1f) * maxAnalogValue));

        builder.Append('F').Append((int)MathF.Round((frame.JoystickX + 1f) / 2f * maxAnalogValue));
        builder.Append('G').Append((int)MathF.Round((frame.JoystickY + 1f) / 2f * maxAnalogValue));
        builder.Append('P').Append((int)MathF.Round(Math.Clamp(frame.Trigger, 0f, 1f) * maxAnalogValue));

        foreach (var (key, button) in StandardButtonKeys)
            if (frame.Buttons.HasFlag(button)) builder.Append(key);

        if (frame.HasSplay)
            for (int finger = 0; finger < 5; finger++)
                builder.Append(SplayKeys[finger]).Append((int)MathF.Round((frame.Splay[finger] / 2f + 0.5f) * maxAnalogValue));

        builder.Append('\n');
        return builder.ToString();
    }
}
