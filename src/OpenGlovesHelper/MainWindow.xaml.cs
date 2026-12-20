using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using OpenGlovesHelper.Controls;
using OpenGlovesHelper.Core;
using OpenGlovesHelper.Core.Connections;
using OpenGlovesHelper.Core.Diagnostics;
using OpenGlovesHelper.Core.Driver;
using OpenGlovesHelper.Core.Encoding;
using OpenGlovesHelper.Core.Model;
using OpenGlovesHelper.Core.Processing;
using OpenGlovesHelper.Core.Protocol;
using OpenGlovesHelper.Core.Session;
using OpenGlovesHelper.Core.Settings;
using OpenGlovesHelper.Core.SteamVr;
using ScottPlot;
using ScottPlot.Plottables;
using ScottPlot.WPF;

namespace OpenGlovesHelper;

public partial class MainWindow : Window
{
    private static readonly string[] OffsetKeys = new string[6] { "x_offset_position", "y_offset_position", "z_offset_position", "x_offset_degrees", "y_offset_degrees", "z_offset_degrees" };

    private readonly AppController _controller;

    private readonly DispatcherTimer _refreshTimer;

    private readonly DispatcherTimer _graphTimer;

    private readonly DispatcherTimer _overlayTimer;

    private readonly Queue<LogEntry> _pendingLog = new Queue<LogEntry>();

    private readonly List<(CheckBox Box, string Name, Func<GloveFrame, double> Selector)> _graphChannels = new List<(CheckBox, string, Func<GloveFrame, double>)>();

    private readonly TextBox[] _offsetBoxes = new TextBox[6];

    private HandSession _session;

    private bool _exiting;

    private bool _initialised;

    private bool _updatingProcessingRadios;

    public MainWindow(AppController controller)
    {
        _controller = controller;
        _session = controller.Right;
        InitializeComponent();
        VersionText.Text = "v" + controller.Version + (controller.LaunchedBySteamVr ? " · started by SteamVR" : "");
        LeftCard.Bind(controller.Left);
        RightCard.Bind(controller.Right);
        ConnectionTypeCombo.ItemsSource = Enum.GetValues<ConnectionType>();
        MappingTargetColumn.ItemsSource = (from button in Enum.GetValues<GloveButtons>()
            where button != GloveButtons.None
            select button).ToArray();
        BuildGraphChannels();
        BuildOffsetGrid();
        BindAppSettings();
        SelectHand(HandSide.Right);
        OnRefreshPorts(this, new RoutedEventArgs());
        _initialised = true;
        foreach (LogEntry entry2 in Log.Snapshot())
        {
            _pendingLog.Enqueue(entry2);
        }
        Log.EntryAdded += delegate(LogEntry entry)
        {
            lock (_pendingLog)
            {
                _pendingLog.Enqueue(entry);
            }
        };
        Tabs.SelectionChanged += delegate(object _, SelectionChangedEventArgs args)
        {
            if (args.Source == Tabs && Tabs.SelectedItem == PoseTab)
            {
                RefreshPoseTab();
            }
        };
        controller.SteamVr.Connected += delegate
        {
            base.Dispatcher.BeginInvoke(new Action(RefreshPoseTab));
        };
        _refreshTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(66.0), DispatcherPriority.Background, delegate
        {
            RefreshStatus();
        }, base.Dispatcher);
        _graphTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50.0), DispatcherPriority.Background, delegate
        {
            RefreshGraph();
        }, base.Dispatcher);
        _overlayTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500.0), DispatcherPriority.Background, delegate
        {
            RefreshVrOverlay();
        }, base.Dispatcher);
        _refreshTimer.Start();
        _graphTimer.Start();
        _overlayTimer.Start();
    }

    public void ExitApplication()
    {
        _exiting = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        _refreshTimer.Stop();
        _graphTimer.Stop();
        _overlayTimer.Stop();
        base.OnClosing(e);
    }

    private void OnHandSelected(object sender, RoutedEventArgs e)
    {
        if (_initialised)
        {
            SelectHand((LeftHandRadio.IsChecked != true) ? HandSide.Right : HandSide.Left);
        }
    }

    private void SelectHand(HandSide hand)
    {
        if (_controller != null)
        {
            _session = _controller.For(hand);
            ConnectionTitle.Text = hand.ToDisplayName() + " glove connection";
            BuildChannelGrid();
            BindHandSettings();
            LoadOffsetsAsync();
            RefreshTrackerList();
        }
    }

    private static Binding Bind(object source, string path, IValueConverter? converter = null)
    {
        return new Binding(path)
        {
            Source = source,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
            Converter = converter,
            ConverterCulture = CultureInfo.InvariantCulture
        };
    }

    private void BindHandSettings()
    {
        HandSettings settings = _session.Settings;
        HandEnabled.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "Enabled"));
        ConnectionTypeCombo.SetBinding(Selector.SelectedItemProperty, Bind(settings, "Connection"));
        PortCombo.SetBinding(ComboBox.TextProperty, Bind(settings, "SerialPort"));
        BaudBox.SetBinding(TextBox.TextProperty, Bind(settings, "BaudRate"));
        DtrCheck.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "AssertDtr"));
        RtsCheck.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "AssertRts"));
        BleNameBox.SetBinding(TextBox.TextProperty, Bind(settings, "BleName"));
        BluetoothNameCombo.SetBinding(ComboBox.TextProperty, Bind(settings, "BluetoothName"));
        MaxAnalogBox.SetBinding(TextBox.TextProperty, Bind(settings, "MaxAnalogValue"));
        StaleBox.SetBinding(TextBox.TextProperty, Bind(settings, "StaleTimeoutSeconds"));
        ForceFeedbackCheck.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "ForceFeedbackEnabled"));
        HapticsCheck.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "HapticsEnabled"));
        KeepAliveCheck.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "KeepAliveNewline"));
        UseFirmwareButtons.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "UseFirmwareButtons"));
        AnalogGrip.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "AnalogGrip"));
        DeriveGrab.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "DeriveGrab"));
        DerivePinch.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "DerivePinch"));
        GrabThreshold.SetBinding(TextBox.TextProperty, Bind(settings, "GrabThreshold"));
        PinchThreshold.SetBinding(TextBox.TextProperty, Bind(settings, "PinchThreshold"));
        _updatingProcessingRadios = true;
        ProcessInApp.IsChecked = settings.Raw.Enabled;
        ProcessInGlove.IsChecked = !settings.Raw.Enabled;
        _updatingProcessingRadios = false;
        SplayEnabledCheck.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "SplayEnabled"));
        CalibrateButtonDoesPoseCheck.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "CalibrateButtonDoesPose"));
        RawDeriveGestures.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings.Raw, "DeriveGestures"));
        RawLockRange.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings.Raw, "LockSensorRange"));
        RawMedianBox.SetBinding(TextBox.TextProperty, Bind(settings.Raw, "MedianWindow"));
        MappingGrid.ItemsSource = new ObservableCollection<ButtonMapping>(settings.ButtonMappings);
        ((ObservableCollection<ButtonMapping>)MappingGrid.ItemsSource).CollectionChanged += delegate
        {
            CommitMappings();
        };
        MappingGrid.CellEditEnding += delegate
        {
            base.Dispatcher.BeginInvoke(new Action(CommitMappings), DispatcherPriority.Background);
        };
        MappingGrid.RowEditEnding += delegate
        {
            base.Dispatcher.BeginInvoke(new Action(CommitMappings), DispatcherPriority.Background);
        };
    }

    private void CommitMappings()
    {
        if (MappingGrid.ItemsSource is IEnumerable<ButtonMapping> mappings)
        {
            _session.Settings.ButtonMappings = mappings.Where((ButtonMapping mapping) => !string.IsNullOrWhiteSpace(mapping.SourceKey)).ToList();
        }
    }

    private void BindAppSettings()
    {
        AppSettings settings = _controller.Settings;

        AdvancedToggle.IsChecked = settings.AdvancedView;
        AdvancedToggle.Checked += (_, _) => SetAdvancedView(true);
        AdvancedToggle.Unchecked += (_, _) => SetAdvancedView(false);
        ApplyViewMode();

        ThemeCombo.ItemsSource = Enum.GetValues<AppTheme>();
        ThemeCombo.SelectedItem = settings.Theme;
        ThemeCombo.SelectionChanged += (_, _) =>
        {
            if (ThemeCombo.SelectedItem is not AppTheme theme || theme == settings.Theme) return;
            settings.Theme = theme;
            ThemeService.Apply(theme);
        };
        LaunchWithSteamVrCheck.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "LaunchWithSteamVr"));
        StartHiddenCheck.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "StartHiddenInTray"));
        ExitWithSteamVrCheck.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "ExitWithSteamVr"));
        LegacyPipesCheck.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "LegacyPipesEnabled"));
        OverlayCheck.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "VrStatusOverlay"));
        LaunchWithSteamVrCheck.Click += delegate
        {
            _controller.ApplyAutoLaunchSetting();
        };
        OverlayCheck.Click += delegate
        {
            _controller.SteamVr.OverlayEnabled = settings.VrStatusOverlay;
        };
        HideHandControllersCheck.SetBinding(ToggleButton.IsCheckedProperty, Bind(settings, "HideHandControllers"));
        HideHandControllersCheck.Click += delegate
        {
            Task.Run((Action)_controller.ApplyHideHandControllers);
        };
    }

    private void BuildChannelGrid()
    {
        HandSettings settings = _session.Settings;
        List<(string, ChannelSettings)> rows = new List<(string, ChannelSettings)>();
        for (int finger2 = 0; finger2 < 5; finger2++)
        {
            rows.Add((GloveFrame.FingerNames[finger2] + " curl", settings.Curl[finger2]));
        }
        for (int finger = 0; finger < 5; finger++)
        {
            rows.Add((GloveFrame.FingerNames[finger] + " splay", settings.Splay[finger]));
        }
        rows.Add(("Joystick X", settings.JoystickX));
        rows.Add(("Joystick Y", settings.JoystickY));
        rows.Add(("Trigger", settings.Trigger));
        Grid grid = ChannelGrid;
        grid.Children.Clear();
        grid.RowDefinitions.Clear();
        grid.ColumnDefinitions.Clear();
        string[] headers = new string[10] { "Channel", "Min", "Max", "Invert", "Filter", "Smooth 0-1", "1€ cutoff", "1€ beta", "Median N", "Deadzone" };
        foreach (string _ in headers)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        for (int column = 0; column < headers.Length; column++)
        {
            Place(new TextBlock
            {
                Text = headers[column],
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0.0, 0.0, 8.0, 4.0)
            }, 0, column);
        }
        for (int index = 0; index < rows.Count; index++)
        {
            var (name, channel) = rows[index];
            int gridRow = index + 1;
            grid.RowDefinitions.Add(new RowDefinition());
            Place(new TextBlock
            {
                Text = name,
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                Margin = new Thickness(0.0, 0.0, 10.0, 0.0)
            }, gridRow, 0);
            Place(NumberBox(channel, "Min"), gridRow, 1);
            Place(NumberBox(channel, "Max"), gridRow, 2);
            CheckBox checkBox = new CheckBox();
            checkBox.SetBinding(ToggleButton.IsCheckedProperty, Bind(channel, "Invert"));
            Place(checkBox, gridRow, 3);
            ComboBox comboBox = new ComboBox();
            comboBox.ItemsSource = Enum.GetValues<FilterType>();
            comboBox.MinWidth = 100.0;
            comboBox.SetBinding(Selector.SelectedItemProperty, Bind(channel, "Filter"));
            Place(comboBox, gridRow, 4);
            Place(NumberBox(channel, "SmoothingStrength"), gridRow, 5);
            Place(NumberBox(channel, "OneEuroMinCutoff"), gridRow, 6);
            Place(NumberBox(channel, "OneEuroBeta"), gridRow, 7);
            Place(NumberBox(channel, "MedianWindow"), gridRow, 8);
            Place(NumberBox(channel, "Deadzone"), gridRow, 9);
        }
        void Place(UIElement element, int row, int column)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            grid.Children.Add(element);
        }
    }

    private static TextBox NumberBox(object source, string path)
    {
        TextBox textBox = new TextBox();
        textBox.Width = 62.0;
        textBox.SetBinding(TextBox.TextProperty, Bind(source, path));
        return textBox;
    }

    private void RefreshRawStatus()
    {
        RawSensorSettings raw = _session.Settings.Raw;
        raw.EnsureSize();
        StringBuilder builder = new StringBuilder();
        builder.AppendLine(_session.RawModeActive ? "Glove is sending raw data" : (raw.Enabled ? "Waiting for the glove to switch to raw…" : "Off (glove sends finished values)"));
        if (_session.RawModeProblem != null)
        {
            builder.AppendLine(_session.RawModeProblem);
        }
        if (_session.RawModeActive)
        {
            for (int finger = 0; finger < 5; finger++)
            {
                var diagnostics = _session.Mixer.Diagnostics[finger];
                string turns = diagnostics.Linear ? "linear" : diagnostics.Turns.ToString(CultureInfo.InvariantCulture);
                string tilt = Math.Abs(raw.Phase[finger]) > 0 ? string.Create(CultureInfo.InvariantCulture, $", tilt {raw.Phase[finger] * 180 / Math.PI:F0}°") : "";
                builder.AppendLine(CultureInfo.InvariantCulture,
                    $"{GloveFrame.FingerNames[finger],-7} sin {diagnostics.Sin,4} [{Range(raw.SinMin[finger], raw.SinMax[finger]),-9}] cos {diagnostics.Cos,4} [{Range(raw.CosMin[finger], raw.CosMax[finger]),-9}] turns {turns}{tilt}");
            }
        }
        RawStatusText.Text = builder.ToString().TrimEnd();
        static string Range(int min, int max)
        {
            if (min <= max)
            {
                return $"{min}-{max}";
            }
            return "learning";
        }
    }

    private void OnProcessingChanged(object sender, RoutedEventArgs e)
    {
        if (_initialised && !_updatingProcessingRadios)
        {
            _session.Settings.Raw.Enabled = ProcessInApp.IsChecked == true;
            Log.Info(_session.Hand.ToDisplayName() + ": finger maths now runs in " + (_session.Settings.Raw.Enabled ? "the app (raw sensor mode)" : "the glove"));
        }
    }

    private void RefreshCalibrationView(GloveFrame? latestRaw, GloveFrame? processed)
    {
        RawSensorSettings raw = _session.Settings.Raw;
        raw.EnsureSize();
        bool rawActive = _session.RawModeActive;

        ProcessingStatusText.Text = raw.Enabled
            ? rawActive ? "Glove is sending raw sensor data - steps 1-3 apply." : _session.RawModeProblem ?? "Asking the glove for raw data…"
            : _session.GloveCalibratedFingers == 0
                ? "The glove has no calibration from this app - it's using its own onboard one. Calibrate here in raw mode, then step 4 (Apply)."
                : _session.GloveCalibratedFingers is { } count && count < 5
                    ? $"The glove holds this app's calibration for {count} of 5 fingers - the rest use its onboard one. Re-apply (step 4)."
                    : "The glove does the maths with its own calibration (box below). Step 3 still fine-tunes the range.";
        AppStepsPanel.IsEnabled = rawActive;
        AppStepsPanel.Opacity = rawActive ? 1.0 : 0.5;
        ZeroStepPanel.IsEnabled = rawActive;
        ZeroStepPanel.Opacity = rawActive ? 1.0 : 0.5;

        // standard LucidGloves firmware can't do raw mode, circles or on-glove calibration: hide those controls
        var helperOnly = _session.Firmware == GloveFirmware.Standard ? Visibility.Collapsed : Visibility.Visible;
        foreach (var element in new FrameworkElement[] { (FrameworkElement)ProcessInApp.Parent, AppStepsPanel, ZeroStepPanel, GloveStepPanel, GloveRelearnButton, GloveForgetButton, RawRelearnButton, RawForgetButton, RawHelpButton })
            element.Visibility = helperOnly;

        FillCircleView(CalibrationVisual, latestRaw, processed);
    }

    private void FillCircleView(CalibrationView view, GloveFrame? latestRaw, GloveFrame? processed) =>
        LiveViews.FillCircles(_session, view, latestRaw, processed);

    private void OnResetTurns(object sender, RoutedEventArgs e)
    {
        _session.Mixer.ResetRotation();
        Log.Info(_session.Hand.ToDisplayName() + ": raw turn count reset");
    }

    private void OnFitSensorRanges(object sender, RoutedEventArgs e)
    {
        RawSensorSettings raw = _session.Settings.Raw;
        raw.EnsureSize();
        bool[] countedTurnsBefore = (from finger in Enumerable.Range(0, 5)
            select !raw.WrapAngle[finger].HasValue).ToArray();
        string[] results = _session.Mixer.FitSensorRanges(raw);
        _session.SendSensorCircles();
        for (int finger2 = 0; finger2 < 5; finger2++)
        {
            Log.Info($"{_session.Hand.ToDisplayName()} {GloveFrame.FingerNames[finger2]}: {results[finger2]}");
        }
        List<string> changed = (from finger in Enumerable.Range(0, 5)
            where !raw.WrapAngle[finger].HasValue != countedTurnsBefore[finger]
            select GloveFrame.FingerNames[finger]).ToList();
        if (changed.Count > 0)
        {
            Log.Warn(_session.Hand.ToDisplayName() + ": " + string.Join(", ", changed) + " changed how they're measured - capture the finger range again (step 2)");
            AutoRangeHint.Text = "Capture the range again: " + string.Join(", ", changed) + " changed measuring mode.";
        }
        _session.Mixer.ResetRotation();
        BindHandSettings();
    }

    private void OnResetSensorRange(object sender, RoutedEventArgs e)
    {
        _session.Settings.Raw.LockSensorRange = false;
        RawSensorMixer.ResetSensorRange(_session.Settings.Raw);
        _session.Mixer.ResetRotation();
        BindHandSettings();
        Log.Info(_session.Hand.ToDisplayName() + ": raw sensor range cleared, spin each finger through a full turn to relearn");
    }

    private void RefreshSplayView(GloveFrame? raw, GloveFrame? processed)
    {
        SplayVisual.IsRightHand = _session.Hand == HandSide.Right;
        for (int finger = 0; finger < 5; finger++)
        {
            ChannelSettings channel = _session.Settings.Splay[finger];
            SplayView.FingerState state = SplayVisual.Fingers[finger];
            bool hasSplay = raw?.HasSplay ?? false;
            state.RawValue = hasSplay ? raw!.Splay[finger] : null;
            state.Output = hasSplay ? processed?.Splay[finger] : null;
            state.Min = channel.Min;
            state.Max = channel.Max;
            state.Center = channel.Center;
            state.Capturing = _session.SplayCaptureProgress(finger);
        }
        if (raw != null && !raw.HasSplay)
        {
            SplayHint.Text = "This glove isn't sending splay data.";
        }
        SplayVisual.InvalidateVisual();
    }

    private void OnSplayCapture(object sender, RoutedEventArgs e)
    {
        if (!_session.SplayCaptureActive)
        {
            _session.StartSplayCapture();
            SplayCaptureButton.Content = "Stop and apply splay range";
            SplayHint.Text = "Capturing… spread and squeeze every finger sideways.";
            return;
        }
        int applied = _session.FinishSplayCapture();
        SplayCaptureButton.Content = "Start capturing splay range";
        SplayHint.Text = ((applied > 0) ? $"Range set for {applied} fingers. Now relax and set the centre." : "Not enough sideways movement captured.");
        BuildChannelGrid();
    }

    private void OnSetSplayCenter(object sender, RoutedEventArgs e)
    {
        SplayHint.Text = (_session.SetSplayCenter() ? "Centre set." : "No recent splay data.");
    }

    private void OnClearSplayCenter(object sender, RoutedEventArgs e)
    {
        ChannelSettings[] splay = _session.Settings.Splay;
        for (int i = 0; i < splay.Length; i++)
        {
            splay[i].Center = null;
        }
        SplayHint.Text = "Centre cleared (midpoint of the range is used).";
    }

    private async void OnApplyToGlove(object sender, RoutedEventArgs e)
    {
        if (!_session.RawModeActive)
        {
            ApplyToGloveHint.Text = "Calibrate in raw mode first ('In this app'), with the glove connected.";
            return;
        }
        ApplyToGloveButton.IsEnabled = false;
        ApplyToGloveHint.Text = "Sending…";
        bool ok = await _session.ApplyCalibrationToGloveAsync();
        ApplyToGloveButton.IsEnabled = true;
        ApplyToGloveHint.Text = (ok ? "Saved on the glove. Check the Log for its replies." : "Nothing to send - fit the sensor circles and set a range first.");
        BindHandSettings();
    }

    private void OnRemoveFromGlove(object sender, RoutedEventArgs e)
    {
        _session.RemoveCalibrationFromGlove();
        ApplyToGloveHint.Text = "Removed - the glove uses its own calibration again.";
    }

    private void OnSetCurlEndpoint(object sender, RoutedEventArgs e)
    {
        bool open = sender is Button { Tag: string tag } && tag == "open";
        AutoRangeHint.Text = (_session.SetCurlEndpoint(open) ? ((open ? "Open" : "Closed") + " position set.") : "No recent data from the glove.");
        BuildChannelGrid();
    }

    private void OnClearCurlEndpoints(object sender, RoutedEventArgs e)
    {
        _session.ClearCurlEndpoints();
        AutoRangeHint.Text = "Open/closed positions removed - 0% and 100% are the ends of the captured range.";
        BuildChannelGrid();
    }

    private void OnAutoRange(object sender, RoutedEventArgs e)
    {
        if (!_session.AutoRangeActive)
        {
            _session.StartAutoRange();
            AutoRangeButton.Content = "Stop and apply range";
            AutoRangeHint.Text = "Capturing… open and close every finger fully.";
        }
        else
        {
            bool applied = _session.FinishAutoRange();
            AutoRangeButton.Content = "Start capturing range";
            AutoRangeHint.Text = (applied ? "Ranges updated from what was captured." : "Not enough movement captured - nothing changed.");
            BuildChannelGrid();
        }
    }

    // ---------------------------------------------------------------- basic / advanced view, Home

    private void SetAdvancedView(bool advanced)
    {
        _controller.Settings.AdvancedView = advanced;
        ApplyViewMode();
    }

    /// <summary>Basic view: Home + Settings (setup does calibration and hand position). Advanced: every tab.</summary>
    private void ApplyViewMode()
    {
        bool advanced = _controller.Settings.AdvancedView;
        foreach (var tab in new[] { LiveTab, CalibrateTab, PoseTab, GraphsTab, TuningTab, RawTab, LogTab })
            tab.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        if (Tabs.SelectedItem is TabItem { Visibility: not Visibility.Visible }) Tabs.SelectedItem = HomeTab;
    }

    private void RefreshHome(GloveFrame? latestRaw, GloveFrame? processed)
    {
        HomeHandView.Frame = processed;
        HomeHandView.Hand = _session.Hand;
        HomeHandView.IsLive = _session.GloveLive;
        HomeHandView.InvalidateVisual();

        string hand = _session.Hand.ToDisplayName();
        HomeGloveText.Text = !_session.Settings.Enabled ? $"{hand} glove: turned off in Settings"
            : _session.GloveLive ? $"{hand} glove: streaming, {_session.Metrics.PacketsPerSecond} packets/s"
            : _session.Status switch
            {
                GloveStatus.Searching => $"{hand} glove: searching…",
                GloveStatus.ConnectedNoData => $"{hand} glove: connected, no data yet",
                GloveStatus.Error => $"{hand} glove: connection problem - {_session.Connection?.LastError}",
                _ => $"{hand} glove: not connected (run Setup)",
            };
        HomeFirmwareText.Text = LiveViews.FirmwareText(_session);

        var snoozedUntil = _controller.Settings.FirmwareTipSnoozedUntil;
        FirmwareTip.Visibility = _session.Firmware == GloveFirmware.Standard && (snoozedUntil == null || snoozedUntil < DateTime.UtcNow)
            ? Visibility.Visible : Visibility.Collapsed;

        // sin/cos gloves in raw mode: the sensor circles (read-only); otherwise a bar per finger (+ force feedback)
        LiveViews.Fill(_session, HomeCircles, HomeBars);

        var setup = _controller.Settings.Setup;
        SetupButton.Content = !setup.Finished && setup.LastStep > 0 ? "Continue setup" : "Setup";
    }

    // ---------------------------------------------------------------- problems banner

    private DateTime _lastProblemCheck = DateTime.MinValue;
    private DateTime _steamVrConnectedSince = DateTime.MaxValue;
    private string _problemsShown = "";
    private bool? _steamOpenGlovesEnabled;
    private readonly string? _steamOpenGlovesFolder = Core.SteamVr.SteamLocator.FindSteamOpenGloves();

    private sealed record Problem(bool Serious, string Text, string FixLabel, Action Fix);

    /// <summary>Things that stop the gloves working in VR, each with a one-click fix, shown above the tabs.</summary>
    private void RefreshProblems()
    {
        if (DateTime.UtcNow - _lastProblemCheck < TimeSpan.FromSeconds(1)) return;
        _lastProblemCheck = DateTime.UtcNow;

        var steamVr = _controller.SteamVr;
        if (!steamVr.IsConnected) _steamVrConnectedSince = DateTime.MaxValue;
        else if (_steamVrConnectedSince == DateTime.MaxValue) _steamVrConnectedSince = DateTime.UtcNow;

        // reading a SteamVR setting waits on the SteamVR thread: do it in the background, show the last answer
        if (_steamOpenGlovesFolder != null && steamVr.IsConnected)
            Task.Run(() => _steamOpenGlovesEnabled = steamVr.GetBool(Core.SteamVr.SteamVrService.SteamOpenGlovesSection, "enable"));

        var problems = new List<Problem>();
        if (_steamOpenGlovesFolder != null && steamVr.IsConnected && _steamOpenGlovesEnabled == true)
            problems.Add(new(false, "Steam's original OpenGloves driver is on - it adds both hands at SteamVR start and fights with this one.", "Turn it off", () => Task.Run(() =>
            {
                bool done = steamVr.SetBool(Core.SteamVr.SteamVrService.SteamOpenGlovesSection, "enable", false);
                _steamOpenGlovesEnabled = done ? false : _steamOpenGlovesEnabled;
                Log.Info(done ? "Steam's OpenGloves driver turned off - restart SteamVR to finish" : "Couldn't turn Steam's OpenGloves driver off");
            })));

        bool driverLoaded = _controller.Left.DriverLink.State == Core.Driver.DriverLinkState.Connected || _controller.Right.DriverLink.State == Core.Driver.DriverLinkState.Connected;
        if (steamVr.IsConnected && !driverLoaded && DateTime.UtcNow - _steamVrConnectedSince > TimeSpan.FromSeconds(8))
            problems.Add(new(true, "SteamVR is running but the OpenGloves Helper driver isn't loaded, so the gloves won't appear in VR.", "Check", () => SetupWindow.Open(_controller, this, SetupWindow.SystemStep)));

        foreach (var session in new[] { _controller.Left, _controller.Right }.Where(candidate => candidate.Settings.Enabled && candidate.Status == GloveStatus.Error))
            problems.Add(new(false, $"{session.Hand.ToDisplayName()} glove: {session.Connection?.LastError ?? "connection problem"}", "Setup", () => SetupWindow.Open(_controller, this, SetupWindow.ConnectStep)));

        string key = string.Join("|", problems.Select(problem => problem.Text));
        if (key == _problemsShown) return;
        _problemsShown = key;
        ProblemsPanel.Children.Clear();
        foreach (var problem in problems)
        {
            var row = new DockPanel();
            var button = new Button { Content = problem.FixLabel, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = System.Windows.VerticalAlignment.Center };
            button.Click += (_, _) =>
            {
                problem.Fix();
                _problemsShown = "";
                _lastProblemCheck = DateTime.MinValue;
            };
            DockPanel.SetDock(button, Dock.Right);
            row.Children.Add(button);
            row.Children.Add(new TextBlock { Text = problem.Text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = System.Windows.VerticalAlignment.Center });
            ProblemsPanel.Children.Add(new Border
            {
                Child = row,
                Background = problem.Serious ? Controls.Palette.PillBad : Controls.Palette.PillWarn,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 6, 6),
                Margin = new Thickness(0, 0, 0, 6),
            });
        }
    }

    private void OnSnoozeFirmwareTip(object sender, RoutedEventArgs e)
    {
        _controller.Settings.FirmwareTipSnoozedUntil = DateTime.UtcNow.AddDays(7);
        FirmwareTip.Visibility = Visibility.Collapsed;
    }

    private void OnOpenFirmwarePorter(object sender, RoutedEventArgs e) => new FirmwarePortWindow { Owner = this }.ShowDialog();

    private void OnOpenSetup(object sender, RoutedEventArgs e) => SetupWindow.Open(_controller, this, step: null);

    private void OnOpenSetupCalibrate(object sender, RoutedEventArgs e) => SetupWindow.Open(_controller, this, SetupWindow.CalibrateStep);

    private void OnOpenSetupTracker(object sender, RoutedEventArgs e) => SetupWindow.Open(_controller, this, SetupWindow.TrackerStep);

    private void RefreshStatus()
    {
        LeftCard.Refresh();
        RightCard.Refresh();
        bool steamVr = _controller.SteamVr.IsConnected;
        SteamVrText.Text = (steamVr ? "SteamVR: connected" : (SteamVrService.IsSteamVrRunning() ? "SteamVR: starting…" : "SteamVR: not running"));
        SteamVrPill.Background = steamVr ? Controls.Palette.PillGood : Controls.Palette.PillNeutral;
        (GloveFrame, GloveFrame)? latest = _session.History.Latest;
        HandView.Frame = latest?.Item2;
        HandView.Hand = _session.Hand;
        HandView.IsLive = _session.GloveLive;
        HandView.InvalidateVisual();
        RefreshProblems();
        if (Tabs.SelectedItem == HomeTab)
        {
            RefreshHome(latest?.Item1, latest?.Item2);
        }
        if (Tabs.SelectedItem == LiveTab)
        {
            RefreshValues(latest?.Item2);
        }
        if (Tabs.SelectedItem == CalibrateTab)
        {
            RefreshRawStatus();
            RefreshCalibrationView(latest?.Item1, latest?.Item2);
            RefreshSplayView(latest?.Item1, latest?.Item2);
        }
        if (Tabs.SelectedItem == TuningTab)
        {
            RefreshKeysSeen(latest?.Item1);
        }
        if (Tabs.SelectedItem == PoseTab)
        {
            RefreshPoseStatus();
        }
        if (Tabs.SelectedItem == RawTab)
        {
            RefreshRaw();
        }
        FlushLog();
    }

    private void RefreshValues(GloveFrame? frame)
    {
        if (frame == null)
        {
            ValuesText.Text = "No data";
        }
        else
        {
            var builder = new StringBuilder();
            for (int finger = 0; finger < 5; finger++)
                builder.AppendLine(CultureInfo.InvariantCulture, $"{GloveFrame.FingerNames[finger],-7} curl {frame.Curl[finger],5:F2}  splay {frame.Splay[finger],5:F2}");
            builder.AppendLine(CultureInfo.InvariantCulture, $"Joystick  {frame.JoystickX,5:F2}, {frame.JoystickY,5:F2}");
            builder.AppendLine(CultureInfo.InvariantCulture, $"Trigger   {frame.Trigger,5:F2}   Grip {frame.Grip:F2}");
            builder.Append($"Buttons   {(frame.Buttons == GloveButtons.None ? "-" : frame.Buttons.ToString())}");
            ValuesText.Text = builder.ToString();
        }
        LinkMetrics metrics = _session.Metrics;
        float[] noise = _session.History.CurlNoise();
        HealthText.Text = $"Packets   {metrics.PacketsPerSecond}/s (total {metrics.PacketsTotal})\nInterval  {metrics.IntervalMeanMs:F1} ms ± {metrics.IntervalJitterMs:F1}\nBad lines {metrics.ParseErrors}\nNoise     {string.Join(" ", noise.Select((float value) => (value * 1000f).ToString("F1", CultureInfo.InvariantCulture)))} (‰ of range)\nTo SteamVR {_session.DriverLink.FramesSent} frames";
    }

    private void RefreshKeysSeen(GloveFrame? raw)
    {
        if (raw == null)
        {
            KeysSeenText.Text = "";
            return;
        }
        HashSet<string> standard = new HashSet<string>(AlphaEncoding.StandardAnalogKeys.Concat(AlphaEncoding.StandardButtonKeys.Keys));
        string[] extra = raw.RawValues.Keys.Where((string key) => !standard.Contains(key)).ToArray();
        KeysSeenText.Text = "Keys in the last packet: " + string.Join(" ", raw.RawValues.Keys) + ((extra.Length != 0) ? ("\nNon-standard (mappable): " + string.Join(" ", extra)) : "");
    }

    private void RefreshRaw()
    {
        LinkMetrics metrics = _session.Metrics;
        RawStatsText.Text = $"{metrics.PacketsPerSecond} packets/s · {metrics.ParseErrors} bad lines" + ((metrics.LastBadLine != null) ? (" · last bad: " + metrics.LastBadLine) : "") + ((_session.LastOutput != null) ? ("\nLast sent to glove: " + _session.LastOutput) : "") + ((_session.LastGloveReply != null) ? ("\nLast glove reply: " + _session.LastGloveReply) : "") + "\nGlove info: " + (_session.GloveInfo ?? "(no reply - firmware older than 4.1-katzmod, or not asked yet)");
        RecordButton.Content = (_session.Recorder.IsRecording ? $"Stop recording ({_session.Recorder.LinesRecorded} lines)" : "Record");
        if (RawPaused.IsChecked != true)
        {
            string[] lines = _session.RecentLines;
            RawLines.Text = string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 60)));
            RawLines.ScrollToEnd();
        }
    }

    private void FlushLog()
    {
        LogEntry[] entries;
        lock (_pendingLog)
        {
            if (_pendingLog.Count == 0)
            {
                return;
            }
            entries = _pendingLog.ToArray();
            _pendingLog.Clear();
        }
        LogBox.AppendText(string.Join("\n", entries.Select((LogEntry entry) => entry.ToString())) + "\n");
        if (LogBox.LineCount > 3000)
        {
            LogBox.Text = string.Join("\n", LogBox.Text.Split('\n').TakeLast(2000));
        }
        LogBox.ScrollToEnd();
    }

    private void BuildGraphChannels()
    {
        for (int finger2 = 0; finger2 < 5; finger2++)
        {
            int index2 = finger2;
            Add(GloveFrame.FingerNames[finger2] + " curl", (GloveFrame frame) => frame.Curl[index2], on: true);
        }
        for (int finger = 0; finger < 5; finger++)
        {
            int index = finger;
            Add(GloveFrame.FingerNames[finger] + " splay", (GloveFrame frame) => frame.Splay[index], on: false);
        }
        Add("Joy X", (GloveFrame frame) => frame.JoystickX, on: false);
        Add("Joy Y", (GloveFrame frame) => frame.JoystickY, on: false);
        Add("Trigger", (GloveFrame frame) => frame.Trigger, on: false);
        Add("Grab", (GloveFrame frame) => frame.Buttons.HasFlag(GloveButtons.Grab) ? 1 : 0, on: false);
        Plot.Plot.Axes.SetLimits(-10.0, 0.0, -1.05, 1.05);
        Plot.Plot.XLabel("seconds");
        void Add(string name, Func<GloveFrame, double> selector, bool on)
        {
            CheckBox box = new CheckBox
            {
                Content = name,
                IsChecked = on
            };
            GraphChannels.Children.Add(box);
            _graphChannels.Add((box, name, selector));
        }
    }

    private void RefreshGraph()
    {
        if (Tabs.SelectedItem != GraphsTab || GraphPaused.IsChecked == true)
        {
            return;
        }
        (GloveFrame, GloveFrame)[] history = _session.History.Snapshot();
        Plot plot = Plot.Plot;
        plot.Clear();
        if (history.Length > 1)
        {
            long now = history[^1].Item2.TimestampTicks;
            double[] xs = history.Select(((GloveFrame Raw, GloveFrame Processed) entry) => (double)(entry.Processed.TimestampTicks - now) / 10000000.0).ToArray();
            bool raw = GraphRaw.IsChecked == true || GraphBoth.IsChecked == true;
            bool processed = GraphProcessed.IsChecked == true || GraphBoth.IsChecked == true;
            foreach (var graphChannel in _graphChannels)
            {
                CheckBox checkBox;
                string name;
                Func<GloveFrame, double> selector;
                (checkBox, name, selector) = graphChannel;
                if (checkBox.IsChecked != true)
                {
                    continue;
                }
                if (processed)
                {
                    Scatter scatter = plot.Add.ScatterLine(xs, history.Select(((GloveFrame Raw, GloveFrame Processed) entry) => selector(entry.Processed)).ToArray());
                    scatter.LegendText = name;
                    scatter.LineWidth = 2f;
                }
                if (raw)
                {
                    Scatter scatter2 = plot.Add.ScatterLine(xs, history.Select(((GloveFrame Raw, GloveFrame Processed) entry) => selector(entry.Raw)).ToArray());
                    scatter2.LegendText = (processed ? (name + " (raw)") : name);
                    scatter2.LinePattern = (processed ? LinePattern.Dotted : LinePattern.Solid);
                }
            }
            plot.ShowLegend(Alignment.UpperLeft);
        }
        plot.Axes.SetLimitsX(-10.0, 0.0);
        if (GraphProcessed.IsChecked == true)
        {
            plot.Axes.SetLimitsY(-1.05, 1.05);
        }
        else
        {
            plot.Axes.AutoScaleY();
        }
        Plot.Refresh();
    }

    private unsafe void RefreshPoseStatus()
    {
        DriverLink link = _session.DriverLink;
        if (link.State == DriverLinkState.Connected)
        {
            DriverStatusPayload? lastStatus = link.LastStatus;
            if (lastStatus.HasValue)
            {
                DriverStatusPayload status = lastStatus.GetValueOrDefault();
                PoseStatusText.Text = $"Added to SteamVR  {((status.DeviceAdded != 0) ? "yes" : "no (appears when the glove streams)")}\nLive              {((status.HandLive != 0) ? "yes" : "no")}{((status.IsCalibrating != 0) ? "   CALIBRATING" : "")}\nTracker           {((status.TrackingReferenceIndex > 0) ? $"#{status.TrackingReferenceIndex}" : "none found")}\nPosition (m)      {status.Position[0]:F3}, {status.Position[1]:F3}, {status.Position[2]:F3}{((status.PoseValid != 0) ? "" : "  (invalid)")}\nRotation (wxyz)   {status.Rotation[0]:F3}, {status.Rotation[1]:F3}, {status.Rotation[2]:F3}, {status.Rotation[3]:F3}\nOffset (m)        {status.OffsetPosition[0]:F3}, {status.OffsetPosition[1]:F3}, {status.OffsetPosition[2]:F3}\nDriver            {link.DriverVersion}";
                return;
            }
        }
        PoseStatusText.Text = ((link.State == DriverLinkState.Connected) ? "Waiting for status…" : "Driver not linked (is SteamVR running with OpenGloves enabled?)");
    }

    private void BuildOffsetGrid()
    {
        string[] labels = new string[6] { "X (m)", "Y (m)", "Z (m)", "X (°)", "Y (°)", "Z (°)" };
        for (int column = 0; column < 6; column++)
        {
            OffsetGrid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = GridLength.Auto
            });
        }
        OffsetGrid.RowDefinitions.Add(new RowDefinition());
        OffsetGrid.RowDefinitions.Add(new RowDefinition());
        for (int index = 0; index < 6; index++)
        {
            TextBlock label = new TextBlock
            {
                Text = labels[index],
                Margin = new Thickness(0.0, 0.0, 6.0, 2.0)
            };
            Grid.SetColumn(label, index);
            OffsetGrid.Children.Add(label);
            _offsetBoxes[index] = new TextBox
            {
                Width = 80.0
            };
            Grid.SetRow(_offsetBoxes[index], 1);
            Grid.SetColumn(_offsetBoxes[index], index);
            OffsetGrid.Children.Add(_offsetBoxes[index]);
        }
    }

    private string OffsetKey(int index)
    {
        return _session.Hand.ToPipeName() + "_" + OffsetKeys[index];
    }

    private async void LoadOffsetsAsync()
    {
        string[] keys = Enumerable.Range(0, 6).Select(OffsetKey).ToArray();
        float?[] values = await Task.Run(() => keys.Select((string key) => _controller.SteamVr.GetPoseSetting(key)).ToArray());
        for (int index = 0; index < 6; index++)
        {
            _offsetBoxes[index].Text = values[index]?.ToString("F4", CultureInfo.InvariantCulture) ?? "";
        }
    }

    private void OnLoadOffsets(object sender, RoutedEventArgs e)
    {
        LoadOffsetsAsync();
    }

    private async void OnApplyOffsets(object sender, RoutedEventArgs e)
    {
        if (!_controller.SteamVr.IsConnected)
        {
            MessageBox.Show(this, "SteamVR isn't running - offsets are stored in SteamVR's settings.", "OpenGloves Helper");
            return;
        }
        List<(string Key, float Value)> updates = new List<(string, float)>();
        for (int index = 0; index < 6; index++)
        {
            if (float.TryParse(_offsetBoxes[index].Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                updates.Add((OffsetKey(index), value));
            }
        }
        HandSession session = _session;
        await Task.Run(delegate
        {
            foreach (var (key, settingValue) in updates)
            {
                _controller.SteamVr.SetPoseSetting(key, settingValue);
            }
        });
        session.DriverLink.RequestSettingsReload();
        Log.Info($"{session.Hand.ToDisplayName()}: applied {updates.Count} pose offsets");
    }

    private void OnCalibrationStart(object sender, RoutedEventArgs e)
    {
        _session.DriverLink.SendPoseCalibration(PoseCalibrationAction.Start);
    }

    private void OnCalibrationComplete(object sender, RoutedEventArgs e)
    {
        _session.DriverLink.SendPoseCalibration(PoseCalibrationAction.Complete);
        base.Dispatcher.BeginInvoke(new Action(LoadOffsetsAsync), DispatcherPriority.Background);
    }

    private void OnCalibrationCancel(object sender, RoutedEventArgs e)
    {
        _session.DriverLink.SendPoseCalibration(PoseCalibrationAction.Cancel);
    }

    private void RefreshTrackerList()
    {
        List<object> items = new List<object> { "Automatic (overlay discovery)" };
        // not the gloves themselves
        items.AddRange(_controller.SteamVr.Devices.Where(device => device.Serial is not ("LHR-E217CD00" or "LHR-E217CD01")));
        TrackerCombo.ItemsSource = items;
        TrackerCombo.SelectedIndex = 0;
    }

    private void OnRefreshTrackers(object sender, RoutedEventArgs e)
    {
        RefreshTrackerList();
    }

    private async void RefreshPoseTab()
    {
        if (_controller.SteamVr.Devices.Count == 0)
        {
            await Task.Delay(1500);
        }
        RefreshTrackerList();
        LoadOffsetsAsync();
    }

    private void OnApplyTracker(object sender, RoutedEventArgs e)
    {
        int index = ((TrackerCombo.SelectedItem is TrackedDeviceInfo device) ? device.Index : (-1));
        _session.Settings.TrackerSerial = ((TrackerCombo.SelectedItem is TrackedDeviceInfo chosen) ? chosen.Serial : "");
        _session.DriverLink.SetTrackingReference(index);
        Log.Info(_session.Hand.ToDisplayName() + ": tracking reference set to " + ((index < 0) ? "automatic" : $"#{index}"));
    }

    private void OnRecord(object sender, RoutedEventArgs e)
    {
        if (_session.Recorder.IsRecording)
        {
            _session.Recorder.Stop();
            Log.Info("Recording saved: " + _session.Recorder.Path);
            return;
        }
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "OpenGlovesHelper", "recordings");
        _session.Recorder.Start(Path.Combine(directory, $"{_session.Hand.ToPipeName()}-{DateTime.Now:yyyyMMdd-HHmmss}.txt"));
    }

    private void OnReplay(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new OpenFileDialog
        {
            Filter = "Glove recordings (*.txt)|*.txt|All files|*.*",
            InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "OpenGlovesHelper", "recordings")
        };
        if (dialog.ShowDialog(this) == true)
        {
            _session.Settings.ReplayPath = dialog.FileName;
            _session.Settings.Connection = ConnectionType.Replay;
            _session.ApplyConnectionSettings();
            BindHandSettings();
        }
    }

    private void OnSendCommand(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(CommandBox.Text))
        {
            _session.SendCommand(CommandBox.Text);
            CommandBox.Clear();
        }
    }

    private void OnCommandKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Return)
        {
            OnSendCommand(sender, e);
        }
    }

    private void OnQuickCommand(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string command })
        {
            _session.SendCommand(command);
        }
    }

    private void OnRefreshPorts(object sender, RoutedEventArgs e)
    {
        string current = PortCombo.Text;
        PortCombo.ItemsSource = SerialGloveConnection.ListPorts();
        PortCombo.Text = current;
    }

    private async void OnRefreshPaired(object sender, RoutedEventArgs e)
    {
        string current = BluetoothNameCombo.Text;
        ComboBox bluetoothNameCombo = BluetoothNameCombo;
        bluetoothNameCombo.ItemsSource = await Task.Run((Func<string[]>)BluetoothClassicGloveConnection.ListPairedDevices);
        BluetoothNameCombo.Text = current;
    }

    private void OnApplyConnection(object sender, RoutedEventArgs e)
    {
        _session.ApplyConnectionSettings();
        _controller.SaveIfChanged();
    }

    private void OnExportDiagnostics(object sender, RoutedEventArgs e)
    {
        try
        {
            string path = _controller.ExportDiagnostics();
            Process.Start("explorer.exe", "/select,\"" + path + "\"");
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, "Export failed: " + exception.Message, "OpenGloves Helper");
        }
    }

    private void OnOpenSettingsFolder(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(SettingsStore.DefaultDirectory);
        Process.Start("explorer.exe", SettingsStore.DefaultDirectory);
    }

    private void RefreshVrOverlay()
    {
        SteamVrService steamVr = _controller.SteamVr;
        if (steamVr.IsConnected && _controller.Settings.VrStatusOverlay)
        {
            DrawingVisual visual = new DrawingVisual();
            using (DrawingContext context = visual.RenderOpen())
            {
                context.DrawRectangle(new SolidColorBrush(System.Windows.Media.Color.FromRgb(244, 246, 249)), null, new Rect(0.0, 0.0, 800.0, 400.0));
                DrawOverlayHand(context, _controller.Left, new Rect(0.0, 0.0, 400.0, 400.0));
                DrawOverlayHand(context, _controller.Right, new Rect(400.0, 0.0, 400.0, 400.0));
            }
            RenderTargetBitmap renderTargetBitmap = new RenderTargetBitmap(800, 400, 96.0, 96.0, PixelFormats.Pbgra32);
            renderTargetBitmap.Render(visual);
            byte[] pixels = new byte[1280000];
            renderTargetBitmap.CopyPixels(pixels, 3200, 0);
            // WPF renders BGRA, SteamVR overlays want RGBA: swap red and blue
            for (int index = 0; index < pixels.Length; index += 4)
                (pixels[index], pixels[index + 2]) = (pixels[index + 2], pixels[index]);
            steamVr.UpdateOverlay(pixels, 800, 400);
        }
    }

    private static void DrawOverlayHand(DrawingContext context, HandSession session, Rect area)
    {
        FormattedText text = new FormattedText($"{session.Hand.ToDisplayName()}: glove {session.Status}, driver {session.DriverLink.State}, {session.Metrics.PacketsPerSecond}/s", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI Semibold"), 16.0, Brushes.Black, 1.0)
        {
            MaxTextWidth = area.Width - 20.0
        };
        context.DrawText(text, new Point(area.Left + 10.0, area.Top + 10.0));
        HandVisual.Draw(context, new Rect(area.Left + 10.0, area.Top + 70.0, area.Width - 20.0, area.Height - 80.0), session.History.Latest?.Processed, session.Hand, session.GloveLive);
    }

}
