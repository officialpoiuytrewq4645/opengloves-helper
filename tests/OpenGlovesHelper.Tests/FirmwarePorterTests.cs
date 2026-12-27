using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using OpenGlovesHelper.Core.Firmware;
using Xunit;
using Xunit.Abstractions;

namespace OpenGlovesHelper.Tests;

/// <summary>Porting real LucidGloves configs (LucidVR P4/P5/v4, DieKatzchen's proto5 + Fae mod) into the helper firmware.</summary>
public class FirmwarePorterTests(ITestOutputHelper output)
{
    private const string Esp32 = "defined(ESP32)";
    private const string Nano = "!defined(ESP32)";

    private static FirmwareConfig Fixture(string name) =>
        FirmwareConfig.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "firmware", name));

    // the helper firmware's own config is the template
    private static FirmwareConfig Template => Fixture("helper-firmware-sincos-mux-ble.ino");

    [Fact]
    public void ParsesBlocksFlagsAndMultiLineDefines()
    {
        var config = Template;
        Assert.Equal("COMM_BLESERIAL", config.Value("COMMUNICATION"));
        Assert.Equal("MUX(3)", config.Value("PIN_INDEX", Esp32));
        Assert.Equal("A3", config.Value("PIN_INDEX", Nano));
        Assert.Contains("27", config.Value("PINS_MUX_SELECT", Esp32));
        Assert.Contains("14", config.Value("PINS_MUX_SELECT", Esp32));
        Assert.Equal("\"lucidgloves-left\"", config.Value("BTSERIAL_DEVICE_NAME"));
        Assert.False(config.Find("NEOPIXEL", "")!.Enabled);
    }

    [Fact]
    public void PortingAConfigOntoItselfChangesNothing()
    {
        var result = FirmwarePorter.Port(Template, Template);
        Assert.Empty(result.Changed);
        Assert.Empty(result.NotMapped);
        Assert.Equal(Template.ToText(), result.Generated.ToText());
    }

    [Theory]
    [InlineData("lucidvr-p4-Config.h")]
    [InlineData("lucidvr-p5-Config.h")]
    [InlineData("lucidvr-v4-2023.ino")]
    [InlineData("diekatzchen-proto5.ino")]
    [InlineData("diekatzchen-faemod.ino")]
    public void EverySharedSettingTakesTheSourceValue(string fixture)
    {
        var source = Fixture(fixture);
        var result = FirmwarePorter.Port(source, Template);
        output.WriteLine($"{fixture}: {result.Changed.Count} changed, not mapped: {string.Join(", ", result.NotMapped)}");
        foreach (var finding in result.Findings) output.WriteLine($"  {finding.Severity}: {finding.Message}");

        foreach (var define in result.Generated.Defines)
        {
            var original = source.Defines.FirstOrDefault(candidate => candidate.Name == define.Name && candidate.Block == define.Block);
            if (original == null) continue;
            Assert.Equal(original.Enabled, define.Enabled);
            if (original.Enabled) Assert.Equal(original.Value, define.Value);
        }

        // the helper firmware's extras stay at the template's values and are reported
        Assert.Contains(result.KeptFromTemplate, name => name.StartsWith("USING_SUPPLY_REFERENCE"));
        // nothing from a LucidGloves config is left behind except settings the helper firmware doesn't have
        Assert.All(result.NotMapped, name => Assert.DoesNotContain("PIN_", name.Split(' ')[0]));
        Assert.DoesNotContain(result.NotMapped, name => name.StartsWith("FLIP_"));
    }

    [Fact]
    public void StockP4GetsItsPinsAndUsbSerial()
    {
        var result = FirmwarePorter.Port(Fixture("lucidvr-p4-Config.h"), Template);
        var generated = result.Generated;
        Assert.Equal("COMM_SERIAL", generated.Value("COMMUNICATION"));
        Assert.Equal("false", generated.Value("USING_MULTIPLEXER"));
        Assert.Equal("MIXING_NONE", generated.Value("FLEXION_MIXING", Esp32));
        Assert.Equal("39", generated.Value("PIN_INDEX", Esp32));
        Assert.Equal("true", generated.Value("USING_FORCE_FEEDBACK"));
        Assert.Contains("FLIP_FLEXION_PER_FINGER[5] = {false, false, false, false, false}", generated.ToText());
        Assert.Contains("FLIP_SPLAY_PER_FINGER[5]   = {true, true, true, true, true}", generated.ToText());
    }

    [Fact]
    public void WifiIsReportedNotCopied()
    {
        string text = Regex.Replace(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "firmware", "lucidvr-p4-Config.h")),
            @"#define COMMUNICATION\s+COMM_SERIAL", "#define COMMUNICATION COMM_WIFISERIAL");
        var result = FirmwarePorter.Port(FirmwareConfig.FromText("Config.h", text), Template);
        Assert.Equal("COMM_BLESERIAL", result.Generated.Value("COMMUNICATION"));
        Assert.Contains(result.Findings, finding => finding.Message.StartsWith("COMMUNICATION COMM_WIFISERIAL"));
    }

    [Fact]
    public void FaeModTurnsOnTheEsp32S3AndNeoPixelFlags()
    {
        var generated = FirmwarePorter.Port(Fixture("diekatzchen-faemod.ino"), Template).Generated;
        Assert.True(generated.Find("ESP32S3", "")!.Enabled);
        Assert.True(generated.Find("NEOPIXEL", "")!.Enabled);
    }

    [Fact]
    public void FindsAdc2WithWifiAndOutputsOnInputOnlyPins()
    {
        string text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "firmware", "lucidvr-p5-Config.h"));
        text = Regex.Replace(text, @"#define COMMUNICATION\s+COMM_SERIAL", "#define COMMUNICATION COMM_WIFISERIAL");
        text = Regex.Replace(text, @"#define PIN_INDEX\s+39", "#define PIN_INDEX 25");
        text = Regex.Replace(text, @"#define PIN_THUMB_MOTOR\s+16", "#define PIN_THUMB_MOTOR 34");
        var findings = FirmwarePorter.CheckPins(FirmwareConfig.FromText("Config.h", text));
        foreach (var finding in findings) output.WriteLine($"{finding.Severity}: {finding.Message}");

        Assert.Contains(findings, finding => finding.Severity == PortSeverity.Warning && finding.Message.StartsWith("PIN_INDEX = GPIO25 is an ADC2 pin"));
        Assert.Contains(findings, finding => finding.Severity == PortSeverity.Error && finding.Message.StartsWith("PIN_THUMB_MOTOR = GPIO34"));
        Assert.Contains(findings, finding => finding.Message.Contains("GPIO34 is used by"));
        Assert.Contains(findings, finding => finding.Severity == PortSeverity.Info && finding.Message.StartsWith("PIN_MENU_BTN = GPIO34"));
    }

    [Fact]
    public void CustomPinsSurviveAMoveToBle()
    {
        // a real community glove: LucidVR main, Bluetooth classic, pots, own joystick/menu/calibrate pins
        var source = Fixture("custom-pins-btserial-Config.h");
        var result = FirmwarePorter.Port(source, Template, "COMM_BLESERIAL");
        Assert.Equal("COMM_BLESERIAL", result.Generated.Value("COMMUNICATION"));
        foreach (var define in source.Defines.Where(define => define.Name.StartsWith("PIN_") && define.Block == Esp32))
            Assert.Equal(define.Value, result.Generated.Value(define.Name, Esp32));
        Assert.Equal("4", result.Generated.Value("PIN_MENU_BTN", Esp32));
        Assert.Equal("25", result.Generated.Value("PIN_JOY_X", Esp32));
        Assert.Empty(result.Findings); // GPIO25 is ADC2, which only Wi-Fi blocks
    }

    [Theory]
    [InlineData(null, "COMM_BTSERIAL")]
    [InlineData("COMM_SERIAL", "COMM_SERIAL")]
    [InlineData("COMM_BTSERIAL", "COMM_BTSERIAL")]
    [InlineData("COMM_BLESERIAL", "COMM_BLESERIAL")]
    public void ConnectionCanBeChosen(string? chosen, string expected) =>
        Assert.Equal(expected, FirmwarePorter.Port(Fixture("custom-pins-btserial-Config.h"), Template, chosen).Generated.Value("COMMUNICATION"));

    [Fact]
    public void ReportsPinsHardCodedInTheCode()
    {
        string folder = Directory.CreateTempSubdirectory("hard-coded-pins-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "Main.cpp"),
                "pinMode(32, INPUT_PULLUP);\n/* digitalRead(5)\n*/\npinMode(PIN_A_BTN, INPUT);\nif (digitalRead(18)) {}\n// analogRead(12)\n");
            var finding = Assert.Single(FirmwarePorter.FindHardCodedPins(folder));
            Assert.StartsWith("Main.cpp line 5 ", finding.Message);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void PortsAFirmwareFolder()
    {
        string work = Path.Combine(Path.GetTempPath(), "porter-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            string source = Path.Combine(work, "my-firmware", "src");
            Directory.CreateDirectory(source);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "firmware", "lucidvr-p5-Config.h"), Path.Combine(source, "Config.h"));
            File.WriteAllText(Path.Combine(source, "Main.cpp"), "// not a config");

            string template = Path.Combine(work, "template");
            Directory.CreateDirectory(template);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "firmware", "helper-firmware-sincos-mux-ble.ino"), Path.Combine(template, "lucidgloves-firmware.ino"));
            File.WriteAllText(Path.Combine(template, "_main.ino"), "// main");

            Assert.EndsWith("Config.h", FirmwarePorter.FindConfigFile(Path.Combine(work, "my-firmware")));
            var result = FirmwarePorter.PortFolder(Path.Combine(work, "my-firmware"), template, Path.Combine(work, "out"));

            string sketch = Path.Combine(work, "out", "lucidgloves-firmware");
            Assert.True(File.Exists(Path.Combine(sketch, "_main.ino")));
            Assert.Equal("COMM_SERIAL", FirmwareConfig.Load(Path.Combine(sketch, "lucidgloves-firmware.ino")).Value("COMMUNICATION"));
            Assert.Contains("Settings copied from your firmware", File.ReadAllText(Path.Combine(work, "out", "PORT_REPORT.md")));
            Assert.NotEmpty(result.Changed);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* temp */ }
        }
    }
}
