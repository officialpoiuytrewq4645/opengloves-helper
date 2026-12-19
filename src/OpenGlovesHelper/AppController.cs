using System.Reflection;
using OpenGlovesHelper.Core;
using OpenGlovesHelper.Core.Diagnostics;
using OpenGlovesHelper.Core.Session;
using OpenGlovesHelper.Core.Settings;
using OpenGlovesHelper.Core.SteamVr;

namespace OpenGlovesHelper;

/// <summary>Owns the two hand sessions, the SteamVR connection and settings persistence.</summary>
public sealed class AppController : IDisposable
{
    private readonly Timer _saveTimer;
    private string _lastSavedJson;

    private readonly bool _persistSettings;

    public AppController(AppSettings settings, bool launchedBySteamVr, bool persistSettings = true)
    {
        Settings = settings;
        _persistSettings = persistSettings;
        LaunchedBySteamVr = launchedBySteamVr;
        Version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
        _lastSavedJson = SettingsStore.Serialize(settings);

        Left = new HandSession(HandSide.Left, settings.Left, $"helper {Version}");
        Right = new HandSession(HandSide.Right, settings.Right, $"helper {Version}");

        SteamVr = new SteamVrService { OverlayEnabled = settings.VrStatusOverlay };
        SteamVr.Connected += OnSteamVrConnected;
        SteamVr.Exited += () => SteamVrExited?.Invoke();

        // settings are edited live from the UI; persist whenever they change
        _saveTimer = new Timer(_ => SaveIfChanged(), null, 2000, 2000);
        _trackerTimer = new Timer(_ => KeepTrackersPinned(), null, 3000, 2000);
    }

    private readonly Timer _trackerTimer;
    private bool _hideSettingSent;

    /// <summary>
    /// Pins each hand's saved tracker (by serial) whenever the driver isn't tracking from it - after SteamVR or the
    /// helper restarts the driver has forgotten it - and keeps the driver's hide-controllers setting in line.
    /// </summary>
    private void KeepTrackersPinned()
    {
        try
        {
            if (!SteamVr.IsConnected)
            {
                _hideSettingSent = false;
                return;
            }

            if (!_hideSettingSent) ApplyHideHandControllers();

            foreach (var session in new[] { Left, Right })
            {
                string serial = session.Settings.TrackerSerial;
                if (string.IsNullOrEmpty(serial) || session.DriverLink.State != Core.Driver.DriverLinkState.Connected) continue;
                var device = SteamVr.Devices.FirstOrDefault(candidate => candidate.Serial == serial);
                if (device == null || session.DriverLink.LastStatus is not { } status || status.TrackingReferenceIndex == device.Index) continue;

                session.DriverLink.SetTrackingReference(device.Index);
                Log.Info($"{session.Hand.ToDisplayName()}: tracking reference pinned to {serial} (#{device.Index})");
            }
        }
        catch (Exception exception)
        {
            Log.Warn($"Tracker pinning: {exception.Message}");
        }
    }

    public void ApplyHideHandControllers()
    {
        _hideSettingSent = SteamVr.SetDriverBool("hide_hand_controllers", Settings.HideHandControllers);
        if (_hideSettingSent) Log.Info($"Hand controllers {(Settings.HideHandControllers ? "hidden from games - the gloves are the hands" : "are hands again")}");
    }

    public string Version { get; }
    public AppSettings Settings { get; }
    public bool LaunchedBySteamVr { get; }
    public HandSession Left { get; }
    public HandSession Right { get; }
    public SteamVrService SteamVr { get; }

    public event Action? SteamVrExited;

    public HandSession For(HandSide hand) => hand == HandSide.Left ? Left : Right;

    public void Start()
    {
        Log.Info($"OpenGloves Helper {Version} starting{(LaunchedBySteamVr ? " (launched by SteamVR)" : "")}");
        Left.Start(Settings.LegacyPipesEnabled);
        Right.Start(Settings.LegacyPipesEnabled);
    }

    private void OnSteamVrConnected()
    {
        // keep the SteamVR registration pointing at this exe, so moving the helper doesn't break auto-launch
        // test runs (--simulate) must not point SteamVR's auto-launch at a dev build
        var exePath = Environment.ProcessPath;
        if (exePath == null || !_persistSettings) return;
        Task.Run(() =>
        {
            var error = SteamVr.RegisterAutoLaunch(exePath, Settings.LaunchWithSteamVr);
            if (error != null) Log.Warn($"SteamVR auto-launch registration: {error}");
            else Log.Info($"SteamVR auto-launch {(Settings.LaunchWithSteamVr ? "enabled" : "disabled")}");
        });
    }

    public void ApplyAutoLaunchSetting() => OnSteamVrConnected();

    public void SaveIfChanged()
    {
        if (!_persistSettings) return;
        try
        {
            var json = SettingsStore.Serialize(Settings);
            if (json == _lastSavedJson) return;
            SettingsStore.Save(Settings);
            _lastSavedJson = json;
        }
        catch (Exception exception)
        {
            Log.Warn($"Could not save settings: {exception.Message}");
        }
    }

    public string ExportDiagnostics()
    {
        var extra = new List<(string, string)>();
        foreach (var session in new[] { Left, Right })
        {
            var lines = session.History.Snapshot().TakeLast(500)
                .Select(entry => string.Join(" ", entry.Raw.RawValues.Select(pair => $"{pair.Key}{pair.Value}")));
            extra.Add(($"{session.Hand.ToPipeName()}-recent-frames.txt", string.Join(Environment.NewLine, lines)));
            extra.Add(($"{session.Hand.ToPipeName()}-status.txt",
                $"glove: {session.Status}\nsource: {session.Connection?.Description}\nerror: {session.Connection?.LastError}\n" +
                $"packets: {session.Metrics.PacketsTotal} ({session.Metrics.PacketsPerSecond}/s), parse errors: {session.Metrics.ParseErrors}\n" +
                $"last bad line: {session.Metrics.LastBadLine}\ndriver link: {session.DriverLink.State} ({session.DriverLink.DriverVersion})\n"));
        }

        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OpenGlovesHelper", "diagnostics");
        return DiagnosticsBundle.Create(directory, SettingsStore.Serialize(Settings), extra);
    }

    public void Dispose()
    {
        _saveTimer.Dispose();
        _trackerTimer.Dispose();
        SaveIfChanged();
        Left.Dispose();
        Right.Dispose();
        SteamVr.Dispose();
    }
}
