using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenGlovesHelper.Core.SteamVr;

/// <summary>
/// Install-time SteamVR changes, done by editing SteamVR's own files while SteamVR is closed (the installer calls the
/// helper with --register-driver / --unregister-driver / --disable-steam-opengloves):
/// - openvrpaths.vrpath "external_drivers": where SteamVR looks for extra drivers (what vrpathreg adddriver edits)
/// - Steam\config\steamvr.vrsettings: per-driver settings, e.g. driver_opengloves.enable = false
/// </summary>
public static class SteamVrRegistration
{
    public static string OpenVrPathsFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "openvr", "openvrpaths.vrpath");

    public static string? SteamVrSettingsFile => SteamLocator.SteamPath() is { } steam ? Path.Combine(steam, "config", "steamvr.vrsettings") : null;

    private static readonly JsonSerializerOptions Indented = new(JsonSerializerOptions.Default) { WriteIndented = true };

    /// <summary>Adds the driver folder to external_drivers (once). Returns a line for the log/installer.</summary>
    public static string RegisterDriver(string driverFolder, string? pathsFile = null)
    {
        pathsFile ??= OpenVrPathsFile;
        driverFolder = Path.GetFullPath(driverFolder).TrimEnd('\\');
        if (!File.Exists(pathsFile)) return $"SteamVR hasn't been run on this PC yet ({pathsFile} missing) - start SteamVR once, then run setup's SteamVR check.";

        var root = JsonNode.Parse(File.ReadAllText(pathsFile))!.AsObject();
        var drivers = root["external_drivers"] as JsonArray ?? new JsonArray();
        root["external_drivers"] = drivers;

        // drop older registrations of a driver with the same folder name (a previous install somewhere else)
        string driverName = Path.GetFileName(driverFolder);
        foreach (var stale in drivers.Where(node => node?.GetValue<string>() is { } existing && Path.GetFileName(existing.TrimEnd('\\')).Equals(driverName, StringComparison.OrdinalIgnoreCase)).ToList())
            drivers.Remove(stale);
        drivers.Add(driverFolder);

        File.WriteAllText(pathsFile, root.ToJsonString(Indented));
        return $"Registered the driver with SteamVR: {driverFolder}";
    }

    public static string UnregisterDriver(string driverFolder, string? pathsFile = null)
    {
        pathsFile ??= OpenVrPathsFile;
        driverFolder = Path.GetFullPath(driverFolder).TrimEnd('\\');
        if (!File.Exists(pathsFile)) return "Nothing to unregister.";

        var root = JsonNode.Parse(File.ReadAllText(pathsFile))!.AsObject();
        if (root["external_drivers"] is not JsonArray drivers) return "Nothing to unregister.";
        int removed = 0;
        foreach (var node in drivers.Where(node => node?.GetValue<string>() is { } existing && existing.TrimEnd('\\').Equals(driverFolder, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            drivers.Remove(node);
            removed++;
        }

        File.WriteAllText(pathsFile, root.ToJsonString(Indented));
        return removed > 0 ? $"Unregistered the driver: {driverFolder}" : "The driver wasn't registered.";
    }

    /// <summary>Sets driver_opengloves.enable = false (Steam's original OpenGloves app), keeping every other setting.</summary>
    public static string DisableSteamOpenGloves(string? settingsFile = null)
    {
        settingsFile ??= SteamVrSettingsFile;
        if (settingsFile == null || !File.Exists(settingsFile)) return "No SteamVR settings file found - nothing to change.";

        var root = JsonNode.Parse(File.ReadAllText(settingsFile))!.AsObject();
        var section = root[SteamVrService.SteamOpenGlovesSection] as JsonObject ?? new JsonObject();
        root[SteamVrService.SteamOpenGlovesSection] = section;
        section["enable"] = false;
        File.WriteAllText(settingsFile, root.ToJsonString(Indented));
        return "Steam's original OpenGloves driver switched off.";
    }

    public static bool SteamVrRunning() => System.Diagnostics.Process.GetProcessesByName("vrserver").Length > 0;
}
