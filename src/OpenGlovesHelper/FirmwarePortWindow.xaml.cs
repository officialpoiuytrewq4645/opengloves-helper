using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using OpenGlovesHelper.Core;
using OpenGlovesHelper.Core.Firmware;

namespace OpenGlovesHelper;

/// <summary>Front end for <see cref="FirmwarePorter"/>: old firmware folder in, helper firmware with the same settings out.</summary>
public partial class FirmwarePortWindow : Window
{
    // the helper firmware ships next to the app (copied from the firmware repo at build time)
    public static string TemplateFolder => Path.Combine(AppContext.BaseDirectory, "firmware", "lucidgloves-firmware");

    private string? _outputFolder;

    public FirmwarePortWindow()
    {
        InitializeComponent();
        ThemeService.ApplyTitleBar(this);
        OutputBox.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OpenGlovesHelper", "firmware",
            "helper-firmware-" + DateTime.Now.ToString("yyyy-MM-dd-HHmm"));
        if (!Directory.Exists(TemplateFolder))
            ResultBox.Text = $"The helper firmware isn't installed next to the app ({TemplateFolder}). Reinstall OpenGloves Helper.";
    }

    private void OnBrowseSource(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "The firmware you flashed last (the folder with the .ino files)" };
        if (dialog.ShowDialog(this) == true) SourceBox.Text = dialog.FolderName;
    }

    private void OnBrowseOutput(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Where to save the new firmware" };
        if (dialog.ShowDialog(this) == true) OutputBox.Text = dialog.FolderName;
    }

    private void OnPort(object sender, RoutedEventArgs e)
    {
        string source = SourceBox.Text.Trim().Trim('"'), output = OutputBox.Text.Trim().Trim('"');
        if (FirmwarePorter.FindConfigFile(source) is not { } configFile)
        {
            ResultBox.Text = "No LucidGloves settings found in that folder. Pick the folder with lucidgloves-firmware.ino (or Config.h for LucidVR's newer firmware).";
            return;
        }

        try
        {
            var result = FirmwarePorter.PortFolder(source, TemplateFolder, output, (ConnectionCombo.SelectedItem as ComboBoxItem)?.Tag as string);
            _outputFolder = output;
            OpenFolderButton.IsEnabled = OpenReportButton.IsEnabled = true;
            ResultBox.Text = Summary(result, configFile, output);
            Log.Info($"Firmware ported from {configFile} to {output}: {result.Changed.Count} settings copied, {result.Findings.Count} problems");
        }
        catch (Exception exception)
        {
            ResultBox.Text = "Couldn't port it: " + exception.Message;
        }
    }

    private static string Summary(PortResult result, string configFile, string output)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"Read {configFile}");
        builder.AppendLine($"Wrote {Path.Combine(output, "lucidgloves-firmware")}");
        builder.AppendLine();
        builder.AppendLine($"Connection: {result.Generated.Value("COMMUNICATION") switch { "COMM_BLESERIAL" => "Bluetooth LE", "COMM_BTSERIAL" => "Bluetooth (classic)", _ => "USB" }}");
        builder.AppendLine(FirmwarePorter.CustomCodeNote);
        builder.AppendLine();
        if (result.Findings.Count == 0) builder.AppendLine("No pin problems found.");
        foreach (var finding in result.Findings.OrderByDescending(finding => finding.Severity))
            builder.AppendLine($"{(finding.Severity == PortSeverity.Error ? "ERROR" : finding.Severity == PortSeverity.Warning ? "Check" : "Note")}: {finding.Message}");
        builder.AppendLine();
        builder.AppendLine($"{result.Changed.Count} settings copied from your firmware:");
        foreach (var (name, block, _, to) in result.Changed) builder.AppendLine($"  {name}{(block == "" ? "" : $" [{block}]")} = {to}");
        if (result.NotMapped.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("Not copied - the helper firmware has no such setting, check by hand:");
            foreach (var name in result.NotMapped) builder.AppendLine("  " + name);
        }

        return builder.ToString();
    }

    private void OnOpenOutput(object sender, RoutedEventArgs e)
    {
        if (_outputFolder != null) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Path.Combine(_outputFolder, "lucidgloves-firmware")}\"") { UseShellExecute = true });
    }

    private void OnOpenReport(object sender, RoutedEventArgs e)
    {
        if (_outputFolder != null) Process.Start(new ProcessStartInfo(Path.Combine(_outputFolder, "PORT_REPORT.md")) { UseShellExecute = true });
    }
}
