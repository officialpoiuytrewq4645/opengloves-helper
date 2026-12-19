using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Valve.VR;

namespace OpenGlovesHelper.Core.SteamVr;

public sealed record TrackedDeviceInfo(int Index, string Serial, string Model, ETrackedDeviceClass Class, ETrackedControllerRole Role)
{
    public override string ToString() => $"#{Index} {Model} ({Serial})" + (Role is ETrackedControllerRole.LeftHand or ETrackedControllerRole.RightHand ? $" [{Role}]" : "");
}

/// <summary>
/// OpenVR client side: only connects while SteamVR is already running (never launches it), handles quit,
/// lists devices for the tracker picker, reads/writes driver settings, registers auto-launch and shows the
/// in-VR status overlay. All calls are made from one dedicated thread.
/// </summary>
public sealed class SteamVrService : IDisposable
{
    public const string AppKey = "poi.opengloves.helper";
    private const string OverlayKey = "poi.opengloves.helper.status";
    private const string PoseSection = "pose_settings";
    public const string DriverSection = "driver_opengloves_helper";

    // Steam's OpenGloves app ships the original driver under this section; it grabs both hands at SteamVR start.
    public const string SteamOpenGlovesSection = "driver_opengloves";

    private readonly Thread _thread;
    private readonly BlockingQueueDispatcher _dispatcher = new();
    private volatile bool _running = true;

    private ulong _overlayHandle;
    private ulong _overlayThumbnailHandle;

    public SteamVrService()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "SteamVR" };
        _thread.Start();
    }

    public bool IsConnected { get; private set; }
    public bool OverlayEnabled { get; set; } = true;
    public IReadOnlyList<TrackedDeviceInfo> Devices { get; private set; } = [];

    public event Action? Connected;
    public event Action? Exited;

    public static bool IsSteamVrRunning() => Process.GetProcessesByName("vrserver").Length > 0;

    /// <summary>Runs an action on the OpenVR thread and waits for it. Returns default if SteamVR isn't connected.</summary>
    public T? Invoke<T>(Func<T> action, int timeoutMs = 2000)
    {
        if (!IsConnected) return default;
        return _dispatcher.Invoke(action, timeoutMs);
    }

    public float? GetPoseSetting(string key) => Invoke(() =>
    {
        EVRSettingsError error = EVRSettingsError.None;
        float value = OpenVR.Settings.GetFloat(PoseSection, key, ref error);
        return error == EVRSettingsError.None ? value : (float?)null;
    });

    public bool SetPoseSetting(string key, float value) => Invoke(() =>
    {
        EVRSettingsError error = EVRSettingsError.None;
        OpenVR.Settings.SetFloat(PoseSection, key, value, ref error);
        return error == EVRSettingsError.None;
    });

    /// <summary>Any SteamVR bool setting (section/key), null if unset or SteamVR isn't connected.</summary>
    public bool? GetBool(string section, string key) => IsConnected ? Invoke(() =>
    {
        EVRSettingsError error = EVRSettingsError.None;
        bool value = OpenVR.Settings.GetBool(section, key, ref error);
        return error == EVRSettingsError.None ? value : (bool?)null;
    }) : null;

    public bool SetBool(string section, string key, bool value) => IsConnected && Invoke(() =>
    {
        EVRSettingsError error = EVRSettingsError.None;
        OpenVR.Settings.SetBool(section, key, value, ref error);
        return error == EVRSettingsError.None;
    });

    public bool? GetDriverBool(string key) => Invoke(() =>
    {
        EVRSettingsError error = EVRSettingsError.None;
        bool value = OpenVR.Settings.GetBool(DriverSection, key, ref error);
        return error == EVRSettingsError.None ? value : (bool?)null;
    });

    public bool SetDriverBool(string key, bool value) => Invoke(() =>
    {
        EVRSettingsError error = EVRSettingsError.None;
        OpenVR.Settings.SetBool(DriverSection, key, value, ref error);
        return error == EVRSettingsError.None;
    });

    /// <summary>Registers the helper with SteamVR and turns auto-launch on/off.</summary>
    public string? RegisterAutoLaunch(string exePath, bool autoLaunch) => Invoke(() =>
    {
        var manifestPath = Path.Combine(Path.GetDirectoryName(exePath)!, "opengloves_helper.vrmanifest");
        var manifest = new
        {
            source = "builtin",
            applications = new[]
            {
                new
                {
                    app_key = AppKey,
                    launch_type = "binary",
                    binary_path_windows = exePath,
                    arguments = "--steamvr",
                    is_dashboard_overlay = true,
                    strings = new { en_us = new { name = "OpenGloves Helper", description = "Glove connection, tuning and diagnostics" } },
                },
            },
        };
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

        var error = OpenVR.Applications.AddApplicationManifest(manifestPath, false);
        if (error != EVRApplicationError.None) return $"AddApplicationManifest failed: {error}";

        error = OpenVR.Applications.SetApplicationAutoLaunch(AppKey, autoLaunch);
        return error != EVRApplicationError.None ? $"SetApplicationAutoLaunch failed: {error}" : null;
    }, 5000);

    /// <summary>Pushes an RGBA image to the dashboard overlay.</summary>
    public void UpdateOverlay(byte[] rgba, int width, int height)
    {
        if (!IsConnected || !OverlayEnabled || _overlayHandle == 0) return;
        _dispatcher.Post(() =>
        {
            var handle = GCHandle.Alloc(rgba, GCHandleType.Pinned);
            try
            {
                OpenVR.Overlay.SetOverlayRaw(_overlayHandle, handle.AddrOfPinnedObject(), (uint)width, (uint)height, 4);
                if (_overlayThumbnailHandle != 0) OpenVR.Overlay.SetOverlayRaw(_overlayThumbnailHandle, handle.AddrOfPinnedObject(), (uint)width, (uint)height, 4);
            }
            finally
            {
                handle.Free();
            }
        });
    }

    private void Run()
    {
        // nothing on this thread may take the helper down: the glove data path doesn't depend on it
        while (_running)
        {
            try
            {
                RunLoop();
            }
            catch (Exception exception)
            {
                Log.Error($"SteamVR client error, retrying in 10s: {exception.Message}");
                try
                {
                    if (IsConnected) Shutdown();
                }
                catch
                {
                    IsConnected = false;
                }

                Thread.Sleep(10000);
            }
        }
    }

    private void RunLoop()
    {
        var lastDeviceRefresh = DateTime.MinValue;

        while (_running)
        {
            if (!IsConnected)
            {
                if (IsSteamVrRunning() && TryInit()) Connected?.Invoke();
                else
                {
                    Thread.Sleep(1000);
                    continue;
                }
            }

            _dispatcher.RunPending(50);
            if (!PollEvents()) continue;

            if (DateTime.UtcNow - lastDeviceRefresh > TimeSpan.FromSeconds(1))
            {
                // a crashed/killed SteamVR never sends VREvent_Quit
                if (!IsSteamVrRunning())
                {
                    Log.Warn("SteamVR went away without quitting");
                    Shutdown();
                    Exited?.Invoke();
                    break;
                }

                Devices = ReadDevices();
                lastDeviceRefresh = DateTime.UtcNow;
            }
        }

        if (IsConnected) Shutdown();
    }

    private bool TryInit()
    {
        EVRInitError error = EVRInitError.None;
        OpenVR.Init(ref error, EVRApplicationType.VRApplication_Overlay);
        if (error != EVRInitError.None)
        {
            Log.Warn($"SteamVR connection failed: {error}");
            Thread.Sleep(3000);
            return false;
        }

        IsConnected = true;
        Log.Info("Connected to SteamVR");
        CreateOverlay();
        return true;
    }

    private void CreateOverlay()
    {
        if (!OverlayEnabled) return;
        var error = OpenVR.Overlay.CreateDashboardOverlay(OverlayKey, "OpenGloves", ref _overlayHandle, ref _overlayThumbnailHandle);
        if (error != EVROverlayError.None)
        {
            Log.Warn($"Could not create the SteamVR dashboard overlay: {error}");
            _overlayHandle = 0;
            _overlayThumbnailHandle = 0;
            return;
        }

        OpenVR.Overlay.SetOverlayWidthInMeters(_overlayHandle, 1.6f);
    }

    // returns false if SteamVR quit
    private bool PollEvents()
    {
        var vrEvent = new VREvent_t();
        uint size = (uint)Marshal.SizeOf<VREvent_t>();
        while (OpenVR.System != null && OpenVR.System.PollNextEvent(ref vrEvent, size))
        {
            if ((EVREventType)vrEvent.eventType == EVREventType.VREvent_Quit)
            {
                Log.Info("SteamVR is quitting");
                OpenVR.System.AcknowledgeQuit_Exiting();
                Shutdown();
                Exited?.Invoke();
                return false;
            }
        }

        return true;
    }

    private void Shutdown()
    {
        IsConnected = false;
        _overlayHandle = 0;
        _overlayThumbnailHandle = 0;
        Devices = [];
        _dispatcher.CancelPending();
        OpenVR.Shutdown();
    }

    private static List<TrackedDeviceInfo> ReadDevices()
    {
        var result = new List<TrackedDeviceInfo>();
        var system = OpenVR.System;
        if (system == null) return result;

        for (uint index = 1; index < OpenVR.k_unMaxTrackedDeviceCount; index++)
        {
            if (!system.IsTrackedDeviceConnected(index)) continue;
            var deviceClass = system.GetTrackedDeviceClass(index);
            if (deviceClass is ETrackedDeviceClass.Invalid or ETrackedDeviceClass.TrackingReference or ETrackedDeviceClass.HMD) continue;

            result.Add(new TrackedDeviceInfo(
                (int)index,
                GetString(system, index, ETrackedDeviceProperty.Prop_SerialNumber_String),
                GetString(system, index, ETrackedDeviceProperty.Prop_ModelNumber_String),
                deviceClass,
                system.GetControllerRoleForTrackedDeviceIndex(index)));
        }

        return result;
    }

    private static string GetString(CVRSystem system, uint index, ETrackedDeviceProperty property)
    {
        var error = ETrackedPropertyError.TrackedProp_Success;
        var builder = new StringBuilder(256);
        system.GetStringTrackedDeviceProperty(index, property, builder, (uint)builder.Capacity, ref error);
        return builder.ToString();
    }

    public void Dispose()
    {
        _running = false;
        _thread.Join(3000);
    }

    /// <summary>Queue of work to run on the OpenVR thread.</summary>
    private sealed class BlockingQueueDispatcher
    {
        private readonly object _lock = new();
        private readonly Queue<Action> _actions = new();
        private readonly AutoResetEvent _signal = new(false);

        public void Post(Action action)
        {
            lock (_lock) _actions.Enqueue(action);
            _signal.Set();
        }

        public T? Invoke<T>(Func<T> action, int timeoutMs)
        {
            var completion = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(() =>
            {
                try
                {
                    completion.TrySetResult(action());
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            });

            try
            {
                return completion.Task.Wait(timeoutMs) ? completion.Task.Result : default;
            }
            catch (AggregateException exception)
            {
                Log.Warn($"SteamVR call failed: {exception.InnerException?.Message}");
                return default;
            }
        }

        public void RunPending(int waitMs)
        {
            _signal.WaitOne(waitMs);
            Action[] actions;
            lock (_lock)
            {
                actions = _actions.ToArray();
                _actions.Clear();
            }

            foreach (var action in actions)
            {
                try
                {
                    action();
                }
                catch (Exception exception)
                {
                    Log.Warn($"SteamVR call failed: {exception.Message}");
                }
            }
        }

        public void CancelPending()
        {
            lock (_lock) _actions.Clear();
        }
    }
}
