using System.Text;
using System.Text.RegularExpressions;

namespace OpenGlovesHelper.Core.Firmware;

/// <summary>One #define in a firmware config file.</summary>
/// <param name="Block">Which conditional block it is in, e.g. "" (top level), "defined(ESP32)", "!defined(ESP32)".</param>
/// <param name="Value">The value text without the comment ("" for a bare flag such as ESP32S3).</param>
/// <param name="Enabled">False for a commented-out define (//#define NEOPIXEL).</param>
/// <param name="LineIndex">First line of the define in the file.</param>
/// <param name="LineCount">Lines it spans (backslash continuations).</param>
public sealed record ConfigDefine(string Name, string Block, string Value, bool Enabled, int LineIndex, int LineCount);

/// <summary>
/// The #defines of a LucidGloves-style firmware config (lucidgloves-firmware.ino, Config.h, ...). Every LucidGloves
/// variant (LucidVR v4/P4, proto5/P5, DieKatzchen's mods, the Fae mod, this helper's firmware) descends from the same
/// config, so names line up; the board blocks (#if defined(ESP32) ... #else) say which value applies where.
/// </summary>
public sealed class FirmwareConfig
{
    private static readonly Regex DefineLine = new(@"^(\s*)(//\s*)?#define\s+([A-Za-z_][A-Za-z0-9_]*)(.*)$");
    private static readonly Regex ConditionLine = new(@"^\s*#\s*(if|ifdef|ifndef|elif|else|endif)\b(.*)$");

    public string FileName { get; }
    public List<string> Lines { get; }
    public List<ConfigDefine> Defines { get; } = [];

    private FirmwareConfig(string fileName, List<string> lines)
    {
        FileName = fileName;
        Lines = lines;
        Parse();
    }

    public static FirmwareConfig FromText(string fileName, string text) =>
        new(fileName, text.Replace("\r\n", "\n").Split('\n').ToList());

    public static FirmwareConfig Load(string path) => FromText(Path.GetFileName(path), File.ReadAllText(path));

    /// <summary>The define with this name in this block, falling back to the top level.</summary>
    public ConfigDefine? Find(string name, string block) =>
        Defines.FirstOrDefault(define => define.Name == name && SameBlock(define.Block, block))
        ?? (block != "" ? null : Defines.FirstOrDefault(define => define.Name == name));

    /// <summary>
    /// Block names compared by meaning: the non-ESP32 branch is written "#else" (-> "!defined(ESP32)") in some configs
    /// and "#elif defined(__AVR__)" in others.
    /// </summary>
    public static bool SameBlock(string first, string second) => Canonical(first) == Canonical(second);

    public static string Canonical(string block) => block.Replace("defined(__AVR__)", "!defined(ESP32)");

    public string? Value(string name, string block = "") => Find(name, block) is { Enabled: true } define ? define.Value : null;

    public IEnumerable<string> Blocks => Defines.Select(define => define.Block).Distinct();

    public string ToText() => string.Join("\r\n", Lines);

    private void Parse()
    {
        var conditions = new Stack<(string Text, bool InElse)>();

        string CurrentBlock() => string.Join(" && ", conditions.Reverse().Select(condition => condition.InElse ? $"!{condition.Text}" : condition.Text));

        for (int index = 0; index < Lines.Count; index++)
        {
            string line = Lines[index];
            var condition = ConditionLine.Match(StripComment(line));
            if (condition.Success)
            {
                string directive = condition.Groups[1].Value, argument = condition.Groups[2].Value.Trim();
                switch (directive)
                {
                    case "if":
                        conditions.Push((Normalise(argument), false));
                        break;
                    case "ifdef":
                        conditions.Push(($"defined({argument})", false));
                        break;
                    case "ifndef":
                        conditions.Push(($"!defined({argument})", false));
                        break;
                    case "elif" when conditions.Count > 0:
                        conditions.Pop();
                        conditions.Push((Normalise(argument), false));
                        break;
                    case "else" when conditions.Count > 0:
                        var top = conditions.Pop();
                        conditions.Push((top.Text, true));
                        break;
                    case "endif" when conditions.Count > 0:
                        conditions.Pop();
                        break;
                }

                continue;
            }

            var define = DefineLine.Match(line);
            if (!define.Success) continue;

            // backslash continuations (PINS_MUX_SELECT spans several lines)
            var value = new StringBuilder(define.Groups[4].Value);
            int count = 1;
            while (StripComment(value.ToString()).TrimEnd().EndsWith('\\') && index + count < Lines.Count)
            {
                value.Append('\n').Append(Lines[index + count]);
                count++;
            }

            bool enabled = !define.Groups[2].Success;
            Defines.Add(new ConfigDefine(define.Groups[3].Value, CurrentBlock(), CleanValue(value.ToString()), enabled, index, count));
            index += count - 1;
        }
    }

    private static string Normalise(string condition) => Regex.Replace(condition, @"\s+", "");

    // value text without comments, whitespace collapsed (comments inside continuation lines included)
    public static string CleanValue(string value)
    {
        var lines = value.Split('\n').Select(StripComment);
        string joined = string.Join(" ", lines).Replace("\\", " ");
        joined = Regex.Replace(joined, @"/\*.*?\*/", " ");
        return Regex.Replace(joined, @"\s+", " ").Trim();
    }

    private static string StripComment(string text)
    {
        bool inString = false;
        for (int index = 0; index < text.Length - 1; index++)
        {
            if (text[index] == '"') inString = !inString;
            if (!inString && text[index] == '/' && text[index + 1] == '/') return text[..index];
        }

        return text;
    }
}
