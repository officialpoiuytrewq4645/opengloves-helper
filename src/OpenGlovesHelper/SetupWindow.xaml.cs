using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using OpenGlovesHelper.Controls;
using OpenGlovesHelper.Core;
using OpenGlovesHelper.Core.Connections;
using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Protocol;
using OpenGlovesHelper.Core.Session;
using OpenGlovesHelper.Core.SteamVr;

namespace OpenGlovesHelper;

/// <summary>
/// Step-by-step setup: connect, check fingers (+ firmware suggestion), calibrate (by firmware), hand position, SteamVR
/// check. Can be closed at any step; it reopens where it was left (AppSettings.Setup).
/// </summary>
public partial class SetupWindow : Window
{
    public const int ConnectStep = 0, CheckStep = 1, CalibrateStep = 2, TrackerStep = 3, SystemStep = 4;
    private const int LastStep = SystemStep;

    private static SetupWindow? _open;

    private readonly AppController _controller;
    private readonly DispatcherTimer _timer;
    private readonly CheckBox[] _invertBoxes = new CheckBox[5];
    private HandSession _session;
    private int _step;
    private bool _loading;
    private DateTime _lastChecklist = DateTime.MinValue;

    public static void Open(AppController controller, Window owner, int? step)
    {
        if (_open != null)
        {
            if (step is { } wanted) _open.GoTo(wanted);
            _open.Activate();
            return;
        }

        var progress = controller.Settings.Setup;
        _open = new SetupWindow(controller, step ?? (progress.Finished ? ConnectStep : progress.LastStep)) { Owner = owner };
        _open.Closed += (_, _) => _open = null;
        _open.Show();
    }

    private SetupWindow(AppController controller, int step)
    {
        _controller = controller;
        // start on a glove that's in use (right if both)
        _session = controller.Right.Settings.Enabled || !controller.Left.Settings.Enabled ? controller.Right : controller.Left;
        InitializeComponent();
        ThemeService.ApplyTitleBar(this);

        for (int finger = 0; finger < 5; finger++)
        {
            int index = finger;
            var box = new CheckBox { Content = GloveFrame.FingerNames[finger], ToolTip = $"{GloveFrame.FingerNames[finger]} reads backwards: flip it" };
            box.Click += (_, _) => _session.Settings.Curl[index].Invert = box.IsChecked == true;
            _invertBoxes[finger] = box;
            InvertPanel.Children.Add(box);
        }

        _loading = true;
        (_session.Hand == HandSide.Left ? LeftRadio : RightRadio).IsChecked = true;
        _loading = false;

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => RefreshLive(), Dispatcher);
        Closed += (_, _) =>
        {
            _timer.Stop();
            _controller.SaveIfChanged();
        };
        GoTo(step);
    }

    // ---------------------------------------------------------------- navigation

    private void GoTo(int step)
    {
        _step = Math.Clamp(step, 0, LastStep);
        _controller.Settings.Setup.LastStep = _step;

        var pages = new FrameworkElement[] { ConnectPage, CheckPage, CalibratePage, TrackerPage, SystemPage };
        var names = new[] { StepConnectName, StepCheckName, StepCalibrateName, StepTrackerName, StepSystemName };
        for (int index = 0; index <= LastStep; index++)
        {
            pages[index].Visibility = index == _step ? Visibility.Visible : Visibility.Collapsed;
            names[index].FontWeight = index == _step ? FontWeights.SemiBold : FontWeights.Normal;
            names[index].SetResourceReference(ForegroundProperty, index == _step ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        }

        BackButton.IsEnabled = _step > 0;
        NextButton.Content = _step == LastStep ? "Done" : "Next";
        LoadPage();
    }

    private void LoadPage()
    {
        _loading = true;
        try
        {
            switch (_step)
            {
                case ConnectStep: LoadConnect(); break;
                case CheckStep:
                    for (int finger = 0; finger < 5; finger++) _invertBoxes[finger].IsChecked = _session.Settings.Curl[finger].Invert;
                    break;
                case CalibrateStep: RawModeCheck.IsChecked = _session.Settings.Raw.Enabled; break;
                case TrackerStep:
                    HideControllersCheck.IsChecked = _controller.Settings.HideHandControllers;
                    RefreshTrackers();
                    break;
                case SystemStep:
                    LaunchWithSteamVrCheck.IsChecked = _controller.Settings.LaunchWithSteamVr;
                    _lastChecklist = DateTime.MinValue;
                    break;
            }
        }
        finally
        {
            _loading = false;
        }

        RefreshLive();
    }

    private void OnNext(object sender, RoutedEventArgs e)
    {
        if (_step == LastStep)
        {
            _controller.Settings.Setup.Finished = true;
            _controller.Settings.Setup.LastStep = 0;
            Close();
            return;
        }

        GoTo(_step + 1);
    }

    private void OnBack(object sender, RoutedEventArgs e) => GoTo(_step - 1);

    private void OnFinishLater(object sender, RoutedEventArgs e) => Close();

    private void OnHandChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsInitialized) return;
        _session = _controller.For(LeftRadio.IsChecked == true ? HandSide.Left : HandSide.Right);
        LoadPage();
    }

    // ---------------------------------------------------------------- 1 connect

    private void LoadConnect()
    {
        var settings = _session.Settings;
        string defaultName = $"lucidgloves-{_session.Hand.ToPipeName()}";
        UseGloveCheck.IsChecked = settings.Enabled;
        (settings.Connection switch
        {
            ConnectionType.BluetoothClassic => BluetoothRadio,
            ConnectionType.BluetoothLe => BleRadio,
            _ => UsbRadio,
        }).IsChecked = true;
        ListPorts(selectLikely: string.IsNullOrEmpty(settings.SerialPort));
        if (!string.IsNullOrEmpty(settings.SerialPort)) PortCombo.Text = settings.SerialPort;
        PairedCombo.Text = string.IsNullOrEmpty(settings.BluetoothName) ? defaultName : settings.BluetoothName;
        BleNameBox.Text = string.IsNullOrEmpty(settings.BleName) ? defaultName : settings.BleName;
        UpdateLinkPanels();
    }

    private void OnUseGloveChanged(object sender, RoutedEventArgs e) => ConnectDetails.IsEnabled = UseGloveCheck.IsChecked == true;

    private void OnLinkChanged(object sender, RoutedEventArgs e) => UpdateLinkPanels();

    private void UpdateLinkPanels()
    {
        if (!IsInitialized) return;
        UsbPanel.Visibility = UsbRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        BluetoothPanel.Visibility = BluetoothRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        BlePanel.Visibility = BleRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ConnectDetails.IsEnabled = UseGloveCheck.IsChecked == true;
    }

    private void ListPorts(bool selectLikely)
    {
        var ports = SerialPortCatalog.List();
        PortCombo.ItemsSource = ports;
        if (selectLikely && ports.FirstOrDefault(port => port.Kind == SerialPortKind.Usb) is { } usb) PortCombo.SelectedItem = usb;
    }

    private void OnFindPorts(object sender, RoutedEventArgs e) => ListPorts(selectLikely: true);

    private async void OnFindPaired(object sender, RoutedEventArgs e)
    {
        string current = PairedCombo.Text;
        PairedCombo.ItemsSource = await Task.Run(BluetoothClassicGloveConnection.ListPairedDevices);
        PairedCombo.Text = current;
    }

    private void OnConnect(object sender, RoutedEventArgs e)
    {
        var settings = _session.Settings;
        settings.Enabled = UseGloveCheck.IsChecked == true;
        settings.Connection = !settings.Enabled ? ConnectionType.None
            : BluetoothRadio.IsChecked == true ? ConnectionType.BluetoothClassic
            : BleRadio.IsChecked == true ? ConnectionType.BluetoothLe
            : ConnectionType.Serial;
        if (PortCombo.SelectedItem is SerialPortInfo port) settings.SerialPort = port.Name;
        else if (!string.IsNullOrWhiteSpace(PortCombo.Text)) settings.SerialPort = PortCombo.Text.Trim().Split(' ')[0];
        settings.BluetoothName = PairedCombo.Text.Trim();
        settings.BleName = BleNameBox.Text.Trim();
        _session.ApplyConnectionSettings();
        _controller.SaveIfChanged();
        Log.Info($"{_session.Hand.ToDisplayName()}: setup connected via {settings.Connection}");
    }

    // ---------------------------------------------------------------- 2 check

    private void OnPortFirmware(object sender, RoutedEventArgs e) => new FirmwarePortWindow { Owner = this }.ShowDialog();

    private void OnSnoozeFirmware(object sender, RoutedEventArgs e)
    {
        _controller.Settings.FirmwareTipSnoozedUntil = DateTime.UtcNow.AddDays(7);
        FirmwareTip.Visibility = Visibility.Collapsed;
    }

    // ---------------------------------------------------------------- 3 calibrate

    private void OnRawModeChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _session.Settings.Raw.Enabled = RawModeCheck.IsChecked == true;
    }

    private void OnFitCircles(object sender, RoutedEventArgs e)
    {
        var raw = _session.Settings.Raw;
        raw.EnsureSize();
        var countedTurnsBefore = Enumerable.Range(0, 5).Select(finger => raw.WrapAngle[finger] == null).ToArray();
        var results = _session.Mixer.FitSensorRanges(raw);
        _session.SendSensorCircles();
        _session.Mixer.ResetRotation();
        for (int finger = 0; finger < 5; finger++) Log.Info($"{_session.Hand.ToDisplayName()} {GloveFrame.FingerNames[finger]}: {results[finger]}");
        bool modeChanged = Enumerable.Range(0, 5).Any(finger => (raw.WrapAngle[finger] == null) != countedTurnsBefore[finger]);
        CaptureHint.Text = modeChanged ? "Circles fitted - now capture the range again (some fingers changed how they're measured)." : "Circles fitted. Now capture the range.";
    }

    private void OnCapture(object sender, RoutedEventArgs e)
    {
        if (!_session.AutoRangeActive)
        {
            _session.StartAutoRange();
            CaptureButton.Content = "Stop and apply range";
            CaptureHint.Text = "Capturing… open and close every finger fully, then stop.";
            return;
        }

        bool applied = _session.FinishAutoRange();
        CaptureButton.Content = "Start capturing range";
        CaptureHint.Text = applied ? "Range saved." : "Not enough movement captured - nothing changed. Try again with bigger movements.";
    }

    private void OnZero(object sender, RoutedEventArgs e)
    {
        _session.Mixer.ResetRotation();
        Log.Info($"{_session.Hand.ToDisplayName()}: turn count zeroed (hand open)");
    }

    private void OnSetEnd(object sender, RoutedEventArgs e)
    {
        bool open = sender is Button { Tag: "open" };
        SetEndHint.Text = _session.SetCurlEndpoint(open) ? $"{(open ? "Open" : "Closed")} position set." : "No recent data from the glove.";
    }

    // ---------------------------------------------------------------- 4 tracker

    private void RefreshTrackers()
    {
        var devices = _controller.SteamVr.Devices.Where(device => device.Serial is not ("LHR-E217CD00" or "LHR-E217CD01")).ToList();
        TrackerCombo.ItemsSource = devices;
        TrackerCombo.SelectedItem = devices.FirstOrDefault(device => device.Serial == _session.Settings.TrackerSerial)
                                    ?? devices.FirstOrDefault(device => device.Role == (_session.Hand == HandSide.Left ? Valve.VR.ETrackedControllerRole.LeftHand : Valve.VR.ETrackedControllerRole.RightHand));
    }

    private void OnRefreshTrackers(object sender, RoutedEventArgs e) => RefreshTrackers();

    private void OnUseTracker(object sender, RoutedEventArgs e)
    {
        if (TrackerCombo.SelectedItem is not TrackedDeviceInfo device) return;
        _session.Settings.TrackerSerial = device.Serial;
        _session.DriverLink.SetTrackingReference(device.Index);
        Log.Info($"{_session.Hand.ToDisplayName()}: tracking reference set to {device.Serial} (#{device.Index})");
    }

    private void OnHideControllers(object sender, RoutedEventArgs e)
    {
        _controller.Settings.HideHandControllers = HideControllersCheck.IsChecked == true;
        Task.Run(_controller.ApplyHideHandControllers);
    }

    private void OnPoseStart(object sender, RoutedEventArgs e) => _session.DriverLink.SendPoseCalibration(PoseCalibrationAction.Start);

    private void OnPoseFinish(object sender, RoutedEventArgs e) => _session.DriverLink.SendPoseCalibration(PoseCalibrationAction.Complete);

    private void OnPoseCancel(object sender, RoutedEventArgs e) => _session.DriverLink.SendPoseCalibration(PoseCalibrationAction.Cancel);

    // ---------------------------------------------------------------- 5 system

    private void OnLaunchWithSteamVr(object sender, RoutedEventArgs e)
    {
        _controller.Settings.LaunchWithSteamVr = LaunchWithSteamVrCheck.IsChecked == true;
        _controller.ApplyAutoLaunchSetting();
    }

    private void BuildChecklist()
    {
        CheckList.Children.Clear();
        bool steamVr = _controller.SteamVr.IsConnected;
        AddCheck(steamVr ? CheckState.Good : CheckState.Neutral, steamVr ? "SteamVR is running." : "SteamVR isn't running - start it to check the rest (or leave this for later).");

        string? registered = SteamLocator.FindRegisteredHelperDriver();
        bool loaded = _controller.Left.DriverLink.State == Core.Driver.DriverLinkState.Connected || _controller.Right.DriverLink.State == Core.Driver.DriverLinkState.Connected;
        if (loaded) AddCheck(CheckState.Good, "The OpenGloves Helper driver is loaded in SteamVR.");
        else if (registered == null) AddCheck(CheckState.Bad, "The OpenGloves Helper driver isn't installed. Run the OpenGloves Helper installer again.");
        else if (steamVr) AddCheck(CheckState.Warn, "The driver is installed but SteamVR didn't load it. In SteamVR: Settings > Startup/Shutdown > Manage add-ons, turn OpenGloves Helper on, then restart SteamVR.");
        else AddCheck(CheckState.Good, $"The OpenGloves Helper driver is installed ({registered}).");

        string? steamOpenGloves = SteamLocator.FindSteamOpenGloves();
        if (steamOpenGloves == null)
        {
            AddCheck(CheckState.Good, "Steam's original OpenGloves app isn't installed (nothing to clash with).");
        }
        else if (!steamVr)
        {
            AddCheck(CheckState.Neutral, "Steam's original OpenGloves app is installed - start SteamVR so setup can check it's switched off.");
        }
        else if (_controller.SteamVr.GetBool(SteamVrService.SteamOpenGlovesSection, "enable") != false)
        {
            AddCheck(CheckState.Warn, "Steam's original OpenGloves driver is on. It adds both hands at SteamVR start and fights with this one.", "Turn it off", () =>
            {
                bool done = _controller.SteamVr.SetBool(SteamVrService.SteamOpenGlovesSection, "enable", false);
                Log.Info(done ? "Steam's OpenGloves driver turned off (takes effect when SteamVR restarts)" : "Couldn't turn Steam's OpenGloves driver off");
                _lastChecklist = DateTime.MinValue;
            });
        }
        else
        {
            AddCheck(CheckState.Good, "Steam's original OpenGloves driver is switched off (restart SteamVR if you just did it).");
        }

        foreach (var session in new[] { _controller.Left, _controller.Right }.Where(candidate => candidate.Settings.Enabled))
        {
            string hand = session.Hand.ToDisplayName();
            if (session.GloveLive) AddCheck(CheckState.Good, $"{hand} glove is streaming.");
            else AddCheck(CheckState.Warn, $"{hand} glove isn't sending data - check step 1.");
            if (steamVr && session.DriverLink.LastStatus is { } status)
                AddCheck(status.TrackingReferenceIndex > 0 ? CheckState.Good : CheckState.Warn,
                    status.TrackingReferenceIndex > 0 ? $"{hand} glove follows tracker #{status.TrackingReferenceIndex}." : $"{hand} glove has no tracker yet - step 4.");
        }
    }

    private enum CheckState { Good, Warn, Bad, Neutral }

    private void AddCheck(CheckState state, string text, string? fixLabel = null, Action? fix = null)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var dot = new Border
        {
            Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 3, 10, 0), VerticalAlignment = VerticalAlignment.Top,
            Background = state switch { CheckState.Good => Palette.Good, CheckState.Warn => Brushes.Goldenrod, CheckState.Bad => Brushes.IndianRed, _ => Palette.Dim },
        };
        DockPanel.SetDock(dot, Dock.Left);
        row.Children.Add(dot);
        if (fixLabel != null && fix != null)
        {
            var button = new Button { Content = fixLabel, Margin = new Thickness(10, 0, 0, 0) };
            button.Click += (_, _) => fix();
            DockPanel.SetDock(button, Dock.Right);
            row.Children.Add(button);
        }

        row.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        CheckList.Children.Add(row);
    }

    // ---------------------------------------------------------------- live refresh

    private void RefreshLive()
    {
        string hand = _session.Hand.ToDisplayName();
        switch (_step)
        {
            case ConnectStep:
                ConnectStatus.Text = !_session.Settings.Enabled ? "" : _session.GloveLive
                    ? $"Connected - {_session.Metrics.PacketsPerSecond} packets/s. Next!"
                    : _session.Status == GloveStatus.Error ? $"Problem: {_session.Connection?.LastError}"
                    : _session.Status == GloveStatus.Searching ? "Looking for the glove…" : "Not connected yet.";
                break;

            case CheckStep:
                FirmwareText.Text = LiveViews.FirmwareText(_session);
                var snoozed = _controller.Settings.FirmwareTipSnoozedUntil;
                FirmwareTip.Visibility = _session.Firmware == GloveFirmware.Standard && (snoozed == null || snoozed < DateTime.UtcNow) ? Visibility.Visible : Visibility.Collapsed;
                LiveViews.Fill(_session, CheckCircles, CheckBars);
                break;

            case CalibrateStep:
                bool helperFirmware = _session.Firmware == GloveFirmware.HelperFirmware;
                bool rawActive = _session.RawModeActive;
                RawChoice.Visibility = helperFirmware ? Visibility.Visible : Visibility.Collapsed;
                RawModeStatus.Text = _session.Settings.Raw.Enabled
                    ? rawActive ? "The glove is sending raw sensor data." : _session.RawModeProblem ?? "Asking the glove for raw data…"
                    : "The glove does the maths itself; the range below still applies.";
                CircleSteps.Visibility = rawActive ? Visibility.Visible : Visibility.Collapsed;
                ZeroStep.Visibility = rawActive ? Visibility.Visible : Visibility.Collapsed;
                RangeLetter.Text = rawActive ? "b" : "a";
                CalibrateIntro.Text = rawActive
                    ? $"{hand} glove sends sensor readings: fit the circles, capture the range, then zero with the hand open."
                    : $"{hand} glove sends finished finger values: capture how far each finger moves. Set open/closed are optional.";
                if (!_session.AutoRangeActive) CaptureButton.Content = "Start capturing range";
                LiveViews.Fill(_session, CalibrateCircles, CalibrateBars);
                break;

            case TrackerStep:
                bool connected = _controller.SteamVr.IsConnected;
                TrackerSteamVrText.Text = connected
                    ? _session.DriverLink.LastStatus is { TrackingReferenceIndex: > 0 } status ? $"SteamVR is running. The glove follows #{status.TrackingReferenceIndex}." : "SteamVR is running. Pick the device on this hand."
                    : "SteamVR isn't running - start it for this step, or skip it for now.";
                if (connected && TrackerCombo.Items.Count == 0 && _controller.SteamVr.Devices.Count > 0) RefreshTrackers();
                break;

            case SystemStep:
                if (DateTime.UtcNow - _lastChecklist > TimeSpan.FromSeconds(1))
                {
                    _lastChecklist = DateTime.UtcNow;
                    BuildChecklist();
                }

                break;
        }
    }
}
