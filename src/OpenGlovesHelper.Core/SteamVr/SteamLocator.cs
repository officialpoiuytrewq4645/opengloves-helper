using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace OpenGlovesHelper.Core.SteamVr;

/// <summary>Finds Steam's OpenGloves app and checks whether the OpenGloves Helper driver is registered with SteamVR.</summary>
public static class SteamLocator
{
    public const string HelperDriverName = "opengloves_helper";

    public static string? SteamPath()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            return (key?.GetValue("SteamPath") as string)?.Replace('/', '\\');
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Every Steam library folder (from steamapps\libraryfolders.vdf).</summary>
    public static IReadOnlyList<string> LibraryFolders()
    {
        var folders = new List<string>();
        string? steam = SteamPath();
        if (steam == null) return folders;
        folders.Add(steam);
        try
        {
            string vdf = File.ReadAllText(Path.Combine(steam, "steamapps", "libraryfolders.vdf"));
            foreach (Match match in Regex.Matches(vdf, "\"path\"\\s+\"([^\"]+)\""))
            {
                string folder = match.Groups[1].Value.Replace(@"\\", @"\");
                if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) folders.Add(folder);
            }
        }
        catch
        {
            // no libraryfolders.vdf: just the Steam folder
        }

        return folders;
    }

    /// <summary>Folder of Steam's "OpenGloves" app (the original driver), or null if it isn't installed.</summary>
    public static string? FindSteamOpenGloves() =>
        LibraryFolders().Select(library => Path.Combine(library, "steamapps", "common", "OpenGlove"))
            .FirstOrDefault(folder => File.Exists(Path.Combine(folder, "driver.vrdrivermanifest")));

    /// <summary>SteamVR's driver registrations (%LOCALAPPDATA%\openvr\openvrpaths.vrpath, external_drivers).</summary>
    public static IReadOnlyList<string> RegisteredDrivers()
    {
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "openvr", "openvrpaths.vrpath");
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (!document.RootElement.TryGetProperty("external_drivers", out var drivers) || drivers.ValueKind != JsonValueKind.Array) return [];
            return drivers.EnumerateArray().Select(driver => driver.GetString() ?? "").Where(driver => driver != "").ToList();
        }
        catch
        {
            return [];
        }
    }

    public static string? FindRegisteredHelperDriver() =>
        RegisteredDrivers().FirstOrDefault(folder => File.Exists(Path.Combine(folder, "bin", "win64", $"driver_{HelperDriverName}.dll")));
}
