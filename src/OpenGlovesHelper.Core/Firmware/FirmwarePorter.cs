using System.Text;
using System.Text.RegularExpressions;

namespace OpenGlovesHelper.Core.Firmware;

public enum PortSeverity
{
    Info,
    Warning, // will probably work badly (ADC2 + Wi-Fi, a pin used twice)
    Error,   // won't work (an output on an input-only pin)
}

public sealed record PortFinding(PortSeverity Severity, string Message);

public sealed class PortResult
{
    public required FirmwareConfig Source { get; init; }
    public required FirmwareConfig Generated { get; init; }
    public List<(string Name, string Block, string From, string To)> Changed { get; } = [];
    public List<string> KeptFromTemplate { get; } = [];
    public List<string> NotMapped { get; } = [];
    public List<PortFinding> Findings { get; } = [];

    public bool HasErrors => Findings.Any(finding => finding.Severity == PortSeverity.Error);
}

/// <summary>
/// Moves a glove's settings (pins, communication, mux, splay, force feedback, buttons...) from any LucidGloves-style
/// firmware into this helper's firmware: every #define the helper firmware's config has takes the source's value from
/// the same board block, flags the source turns on (ESP32S3, NEOPIXEL) are turned on, and the result is checked for
/// pin problems. Nothing is guessed: settings it can't place are listed for the user.
/// </summary>
public static class FirmwarePorter
{
    public const string TemplateConfigFile = "lucidgloves-firmware.ino";

    // settings that only exist in the helper firmware: kept at its (off) defaults and reported
    private static readonly string[] SupportedCommunication = ["COMM_SERIAL", "COMM_BTSERIAL", "COMM_BLESERIAL"];

    // the helper firmware flips each finger separately (const bool arrays); older configs have one flag for all
    private static readonly (string Array, string Flag)[] PerFingerFlips = [("FLIP_FLEXION_PER_FINGER", "FLIP_FLEXION"), ("FLIP_SPLAY_PER_FINGER", "FLIP_SPLAY")];

    private static readonly HashSet<string> HelperOnlyNames = ["USING_SUPPLY_REFERENCE", "PIN_SUPPLY_REFERENCE", "USING_HAPTIC_MOTOR", "PIN_HAPTIC_MOTOR"];

    /// <summary>The config file of a firmware folder: Config.h (LucidVR's newer layout) or the .ino holding the settings.</summary>
    public static string? FindConfigFile(string folder)
    {
        if (!Directory.Exists(folder)) return null;
        var candidates = Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".h", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".ino", StringComparison.OrdinalIgnoreCase))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}.", StringComparison.Ordinal))
            .ToList();
        return candidates
            .Select(path => (Path: path, Text: File.ReadAllText(path)))
            .Where(file => Regex.IsMatch(file.Text, @"^\s*#define\s+COMMUNICATION\b", RegexOptions.Multiline) && file.Text.Contains("PIN_THUMB"))
            .OrderBy(file => Path.GetFileName(file.Path).Equals("Config.h", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .Select(file => file.Path)
            .FirstOrDefault();
    }

    /// <param name="communication">COMM_SERIAL, COMM_BTSERIAL or COMM_BLESERIAL; null keeps the source's connection.</param>
    public static PortResult Port(FirmwareConfig source, FirmwareConfig template, string? communication = null)
    {
        if (communication != null && !SupportedCommunication.Contains(communication))
            throw new ArgumentException($"{communication} isn't available in the helper firmware", nameof(communication));

        var lines = new List<string>(template.Lines);
        var result = new PortResult { Source = source, Generated = template };
        var used = new HashSet<ConfigDefine>();

        // bottom up, so replacing a multi-line define doesn't move the ones still to do
        foreach (var target in template.Defines.OrderByDescending(define => define.LineIndex))
        {
            var match = source.Defines.FirstOrDefault(define => define.Name == target.Name && FirmwareConfig.SameBlock(define.Block, target.Block))
                        ?? (target.Block == "" ? null : source.Defines.FirstOrDefault(define => define.Name == target.Name && define.Block == "" && !source.Defines.Any(other => other.Name == target.Name && other.Block != "")));
            if (match != null && target.Name == "COMMUNICATION" && communication != null)
            {
                used.Add(match);
                match = match with { Value = communication };
            }
            if (match != null && target.Name == "COMMUNICATION" && !SupportedCommunication.Contains(match.Value))
            {
                used.Add(match);
                result.Findings.Add(new(PortSeverity.Warning, $"COMMUNICATION {match.Value} isn't available in the helper firmware - kept {target.Value}. Options: {string.Join(", ", SupportedCommunication)}."));
                continue;
            }
            if (match == null)
            {
                if (HelperOnlyNames.Contains(target.Name)) result.KeptFromTemplate.Add(Describe(target));
                continue;
            }

            used.Add(match);
            if (match.Enabled == target.Enabled && match.Value == target.Value) continue;

            var replacement = Rewrite(template.Lines[target.LineIndex], target, match, source);
            lines.RemoveRange(target.LineIndex, target.LineCount);
            lines.InsertRange(target.LineIndex, replacement);
            string from = target.Enabled ? target.Value : "(off)", to = match.Enabled ? match.Value : "(off)";
            result.Changed.Insert(0, (target.Name, target.Block, from == "" ? "(on)" : from, to == "" ? "(on)" : to));
        }

        foreach (var (arrayName, flagName) in PerFingerFlips)
        {
            int templateLine = lines.FindIndex(line => Regex.IsMatch(line, $@"\b{arrayName}\s*\["));
            if (templateLine < 0) continue;
            int sourceLine = source.Lines.FindIndex(line => Regex.IsMatch(line, $@"\b{arrayName}\s*\["));
            string? newLine = null;
            if (sourceLine >= 0)
                newLine = source.Lines[sourceLine];
            else if (source.Value(flagName) is "true" or "false" && source.Find(flagName, "") is { } flag)
            {
                newLine = Regex.Replace(lines[templateLine], @"\{[^}]*\}", "{" + string.Join(", ", Enumerable.Repeat(flag.Value, 5)) + "}");
                used.Add(flag);
            }

            if (newLine != null && newLine.Trim() != lines[templateLine].Trim())
            {
                result.Changed.Add((arrayName, "", Regex.Match(lines[templateLine], @"\{[^}]*\}").Value, Regex.Match(newLine, @"\{[^}]*\}").Value));
                lines[templateLine] = newLine;
            }
        }

        foreach (var define in source.Defines.Where(define => define.Enabled && !used.Contains(define)))
            if (!template.Defines.Any(target => target.Name == define.Name))
                result.NotMapped.Add($"{Describe(define)} = {define.Value}");

        var generated = FirmwareConfig.FromText(template.FileName, string.Join("\n", lines));
        var final = new PortResult { Source = source, Generated = generated };
        final.Changed.AddRange(result.Changed);
        final.KeptFromTemplate.AddRange(result.KeptFromTemplate);
        final.NotMapped.AddRange(result.NotMapped);
        final.Findings.AddRange(result.Findings);
        final.Findings.AddRange(CheckPins(generated));
        return final;
    }

    private static string Describe(ConfigDefine define) => define.Block == "" ? define.Name : $"{define.Name} [{define.Block}]";

    // the template's line(s) with the source's value; the template's comment is kept on single-line defines
    private static IEnumerable<string> Rewrite(string templateLine, ConfigDefine target, ConfigDefine match, FirmwareConfig source)
    {
        if (target.LineCount > 1 || match.LineCount > 1)
        {
            var sourceLines = source.Lines.GetRange(match.LineIndex, match.LineCount);
            return sourceLines.Select((line, index) => index == 0 && !match.Enabled ? line : index == 0 ? Uncomment(line) : line);
        }

        var parts = Regex.Match(templateLine, @"^(\s*)(?://\s*)?#define\s+\S+(.*)$");
        string indent = parts.Groups[1].Value;
        string rest = parts.Groups[2].Value;
        int commentIndex = rest.IndexOf("//", StringComparison.Ordinal);
        string comment = commentIndex >= 0 ? " " + rest[commentIndex..].Trim() : "";
        string body = match.Value == "" ? $"#define {target.Name}" : $"#define {target.Name} {match.Value}";
        return [match.Enabled ? $"{indent}{body}{comment}" : $"{indent}//{body}{comment}"];
    }

    private static string Uncomment(string line) => Regex.Replace(line, @"^(\s*)//\s*#define", "$1#define");

    /// <summary>Copies the helper firmware folder to outputFolder with the ported config and a PORT_REPORT.md.</summary>
    public static PortResult PortFolder(string sourceFolder, string templateFolder, string outputFolder, string? communication = null)
    {
        string sourceConfig = FindConfigFile(sourceFolder) ?? throw new FileNotFoundException("No LucidGloves config (a file with #define COMMUNICATION and PIN_THUMB) in " + sourceFolder);
        var result = Port(FirmwareConfig.Load(sourceConfig), FirmwareConfig.Load(Path.Combine(templateFolder, TemplateConfigFile)), communication);
        result.Findings.AddRange(FindHardCodedPins(sourceFolder));

        // Arduino wants the sketch folder named after the main .ino
        string sketchFolder = Path.Combine(outputFolder, "lucidgloves-firmware");
        Directory.CreateDirectory(sketchFolder);
        foreach (var file in Directory.EnumerateFiles(templateFolder))
            if (!Path.GetFileName(file).Equals(TemplateConfigFile, StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".faemod", StringComparison.OrdinalIgnoreCase))
                File.Copy(file, Path.Combine(sketchFolder, Path.GetFileName(file)), overwrite: true);
        File.WriteAllText(Path.Combine(sketchFolder, TemplateConfigFile), result.Generated.ToText());
        File.WriteAllText(Path.Combine(outputFolder, "PORT_REPORT.md"), Report(result, sourceConfig));
        return result;
    }

    public const string CustomCodeNote = "Only settings are copied. If you (or whoever made your firmware) changed the code itself, those changes aren't in the new firmware.";

    // stock firmware has this one line; the helper firmware handles GPIO32 itself
    private static readonly Regex StockPinLine = new(@"pinMode\s*\(\s*32\s*,");
    private static readonly Regex HardCodedPin = new(@"\b(?:pinMode|digitalRead|digitalWrite|analogRead|analogWrite|ledcAttach|ledcAttachPin|attach)\s*\(\s*\d+\s*[,)]");

    /// <summary>Pins written as plain numbers in the source's code instead of its settings: the port can't carry those over.</summary>
    public static List<PortFinding> FindHardCodedPins(string sourceFolder)
    {
        var findings = new List<PortFinding>();
        foreach (var path in Directory.EnumerateFiles(sourceFolder, "*.*", SearchOption.AllDirectories)
                     .Where(path => Path.GetExtension(path).ToLowerInvariant() is ".ino" or ".cpp" or ".h"))
        {
            var lines = Regex.Replace(File.ReadAllText(path), @"/\*.*?\*/", comment => new string('\n', comment.Value.Count(character => character == '\n')), RegexOptions.Singleline).Split('\n');
            for (int index = 0; index < lines.Length; index++)
            {
                string code = lines[index].Split("//")[0].Trim();
                if (HardCodedPin.IsMatch(code) && !StockPinLine.IsMatch(code))
                    findings.Add(new(PortSeverity.Warning, $"{Path.GetFileName(path)} line {index + 1} uses a pin number directly ({code}) - that isn't copied, check what it's for."));
            }
        }

        return findings;
    }

    public static string Report(PortResult result, string sourcePath)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# Firmware port report").AppendLine();
        builder.AppendLine($"Settings taken from `{sourcePath}`, put into the OpenGloves Helper firmware.").AppendLine();
        builder.AppendLine(CustomCodeNote).AppendLine();
        builder.AppendLine("## Problems");
        if (result.Findings.Count == 0) builder.AppendLine("None found.");
        foreach (var finding in result.Findings.OrderByDescending(finding => finding.Severity)) builder.AppendLine($"- **{finding.Severity}:** {finding.Message}");
        builder.AppendLine().AppendLine("## Settings copied from your firmware");
        foreach (var (name, block, from, to) in result.Changed) builder.AppendLine($"- `{name}`{(block == "" ? "" : $" ({block})")}: {from} -> **{to}**");
        builder.AppendLine().AppendLine("## Not copied (no matching setting in the helper firmware - check by hand)");
        if (result.NotMapped.Count == 0) builder.AppendLine("Nothing.");
        foreach (var name in result.NotMapped) builder.AppendLine($"- `{name}`");
        builder.AppendLine().AppendLine("## Helper firmware extras (left off - turn on if your glove has them)");
        foreach (var name in result.KeptFromTemplate) builder.AppendLine($"- `{name}`");
        return builder.ToString();
    }

    // ---------------------------------------------------------------- pin checks

    private static readonly int[] Esp32Adc2 = [0, 2, 4, 12, 13, 14, 15, 25, 26, 27];
    private static readonly int[] Esp32InputOnly = [34, 35, 36, 37, 38, 39];
    private static readonly int[] Esp32S3Adc2 = Enumerable.Range(11, 10).ToArray();

    private static readonly string[] Fingers = ["THUMB", "INDEX", "MIDDLE", "RING", "PINKY"];

    public static List<PortFinding> CheckPins(FirmwareConfig config)
    {
        var findings = new List<PortFinding>();
        const string esp32 = "defined(ESP32)";
        if (!config.Blocks.Contains(esp32)) return findings; // only ESP32 rules for now

        bool S3 = config.Find("ESP32S3", "") is { Enabled: true };
        string communication = config.Value("COMMUNICATION") ?? "";
        bool wifi = communication == "COMM_WIFISERIAL"; // the ESP32's ADC2 is shared with the Wi-Fi radio (not with Bluetooth)
        bool multiplexer = IsTrue(config.Value("USING_MULTIPLEXER"));
        bool splay = IsTrue(config.Value("USING_SPLAY"));
        bool forceFeedback = IsTrue(config.Value("USING_FORCE_FEEDBACK"));
        bool sinCos = (config.Value("FLEXION_MIXING", esp32) ?? config.Value("FLEXION_MIXING") ?? "") == "MIXING_SINCOS";
        bool joystick = !IsTrue(config.Value("JOYSTICK_BLANK"));

        // (pin name, analog input?, output?) for everything the config actually uses
        var pins = new List<(string Name, bool Analog, bool Output)>();
        foreach (var finger in Fingers)
        {
            pins.Add(($"PIN_{finger}", true, false));
            if (sinCos) pins.Add(($"PIN_{finger}_SECOND", true, false));
            if (splay) pins.Add(($"PIN_{finger}_SPLAY", true, false));
            if (forceFeedback) pins.Add(($"PIN_{finger}_MOTOR", false, true));
        }

        if (joystick) pins.AddRange([("PIN_JOY_X", true, false), ("PIN_JOY_Y", true, false), ("PIN_JOY_BTN", false, false)]);
        pins.AddRange([("PIN_A_BTN", false, false), ("PIN_B_BTN", false, false), ("PIN_MENU_BTN", false, false), ("DEBUG_LED", false, true)]);
        if (IsTrue(config.Value("USING_CALIB_PIN"))) pins.Add(("PIN_CALIB", false, false));
        if (!IsTrue(config.Value("TRIGGER_GESTURE"))) pins.Add(("PIN_TRIG_BTN", false, false));
        if (!IsTrue(config.Value("GRAB_GESTURE"))) pins.Add(("PIN_GRAB_BTN", false, false));
        if (!IsTrue(config.Value("PINCH_GESTURE"))) pins.Add(("PIN_PNCH_BTN", false, false));
        if (IsTrue(config.Value("USING_HAPTIC_MOTOR"))) pins.Add(("PIN_HAPTIC_MOTOR", false, true));
        if (multiplexer) pins.Add(("MUX_INPUT", true, false));

        var gpioUsers = new Dictionary<int, List<string>>();
        foreach (var (name, analog, output) in pins)
        {
            string? value = config.Value(name, esp32);
            if (value == null || !int.TryParse(value.Trim(), out int gpio)) continue; // MUX(n), A0, LED_BUILTIN...

            if (!gpioUsers.TryGetValue(gpio, out var users)) gpioUsers[gpio] = users = [];
            users.Add(name);

            if (output && !S3 && Esp32InputOnly.Contains(gpio))
                findings.Add(new(PortSeverity.Error, $"{name} = GPIO{gpio}, but GPIO34-39 on an ESP32 are input-only - it can't drive anything."));
            if (name.EndsWith("_BTN") && !S3 && Esp32InputOnly.Contains(gpio))
                findings.Add(new(PortSeverity.Info, $"{name} = GPIO{gpio}: GPIO34-39 have no built-in pull-up, so the button needs its own resistor to 3.3V. No button there? Set it to an unused pin (e.g. GPIO4), or it can press itself."));
            if (analog && wifi && (S3 ? Esp32S3Adc2 : Esp32Adc2).Contains(gpio))
                findings.Add(new(PortSeverity.Warning, $"{name} = GPIO{gpio} is an ADC2 pin: ADC2 can't read while Wi-Fi is on. Use an ADC1 pin ({(S3 ? "GPIO1-10" : "GPIO32-39")}) or a different connection."));
        }

        if (multiplexer && config.Value("PINS_MUX_SELECT", esp32) is { } select)
            foreach (Match number in Regex.Matches(select, @"\b\d+\b"))
            {
                int gpio = int.Parse(number.Value);
                if (!S3 && Esp32InputOnly.Contains(gpio)) findings.Add(new(PortSeverity.Error, $"Mux select pin GPIO{gpio} is input-only on an ESP32."));
                if (!gpioUsers.TryGetValue(gpio, out var users)) gpioUsers[gpio] = users = [];
                users.Add("PINS_MUX_SELECT");
            }

        foreach (var (gpio, users) in gpioUsers.Where(pair => pair.Value.Count > 1))
            findings.Add(new(PortSeverity.Warning, $"GPIO{gpio} is used by {string.Join(", ", users)}."));

        return findings;
    }

    private static bool IsTrue(string? value) => value is "true" or "1";
}
