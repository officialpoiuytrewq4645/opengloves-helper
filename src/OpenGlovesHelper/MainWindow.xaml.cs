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
        string[] array = headers;
        for (int i = 0; i < array.Length; i++)
        {
            _ = array[i];
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = GridLength.Auto
            });
        }
        grid.RowDefinitions.Add(new RowDefinition());
        for (int column2 = 0; column2 < headers.Length; column2++)
        {
            Place(new TextBlock
            {
                Text = headers[column2],
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0.0, 0.0, 8.0, 4.0)
            }, 0, column2);
        }
        for (int index = 0; index < rows.Count; index++)
        {
            (string, ChannelSettings) tuple = rows[index];
            string name = tuple.Item1;
            ChannelSettings channel = tuple.Item2;
            int row2 = index + 1;
            grid.RowDefinitions.Add(new RowDefinition());
            Place(new TextBlock
            {
                Text = name,
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                Margin = new Thickness(0.0, 0.0, 10.0, 0.0)
            }, row2, 0);
            Place(NumberBox(channel, "Min"), row2, 1);
            Place(NumberBox(channel, "Max"), row2, 2);
            CheckBox checkBox = new CheckBox();
            checkBox.SetBinding(ToggleButton.IsCheckedProperty, Bind(channel, "Invert"));
            Place(checkBox, row2, 3);
            ComboBox comboBox = new ComboBox();
            comboBox.ItemsSource = Enum.GetValues<FilterType>();
            comboBox.MinWidth = 100.0;
            comboBox.SetBinding(Selector.SelectedItemProperty, Bind(channel, "Filter"));
            Place(comboBox, row2, 4);
            Place(NumberBox(channel, "SmoothingStrength"), row2, 5);
            Place(NumberBox(channel, "OneEuroMinCutoff"), row2, 6);
            Place(NumberBox(channel, "OneEuroBeta"), row2, 7);
            Place(NumberBox(channel, "MedianWindow"), row2, 8);
            Place(NumberBox(channel, "Deadzone"), row2, 9);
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
                RawSensorMixer.FingerDiagnostics diagnostics = _session.Mixer.Diagnostics[finger];
                string obj = (diagnostics.Linear ? "linear" : diagnostics.Turns.ToString(CultureInfo.InvariantCulture));
                object obj2;
                IFormatProvider invariantCulture;
                if (!(Math.Abs(raw.Phase[finger]) > 0.0))
                {
                    obj2 = "";
                }
                else
                {
                    invariantCulture = CultureInfo.InvariantCulture;
                    IFormatProvider provider = invariantCulture;
                    DefaultInterpolatedStringHandler handler = new DefaultInterpolatedStringHandler(8, 1, invariantCulture);
                    handler.AppendLiteral(", tilt ");
                    handler.AppendFormatted(raw.Phase[finger] * 180.0 / Math.PI, "F0");
                    handler.AppendLiteral("°");
                    obj2 = string.Create(provider, ref handler);
                }
                string method = "turns " + obj + (string?)obj2;
                StringBuilder stringBuilder = builder;
                invariantCulture = CultureInfo.InvariantCulture;
                IFormatProvider provider2 = invariantCulture;
                StringBuilder.AppendInterpolatedStringHandler handler2 = new StringBuilder.AppendInterpolatedStringHandler(17, 6, stringBuilder, invariantCulture);
                handler2.AppendFormatted<string>(GloveFrame.FingerNames[finger], -7);
                handler2.AppendLiteral(" sin ");
                handler2.AppendFormatted(diagnostics.Sin, 4);
                handler2.AppendLiteral(" [");
                handler2.AppendFormatted<string>(Range(raw.SinMin[finger], raw.SinMax[finger]), -9);
                handler2.AppendLiteral("] cos ");
                handler2.AppendFormatted(diagnostics.Cos, 4);
                handler2.AppendLiteral(" [");
                handler2.AppendFormatted<string>(Range(raw.CosMin[finger], raw.CosMax[finger]), -9);
                handler2.AppendLiteral("] ");
                handler2.AppendFormatted(method);
                stringBuilder.AppendLine(provider2, ref handler2);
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
        TextBlock processingStatusText = ProcessingStatusText;
        object text;
        DefaultInterpolatedStringHandler handler;
        if (raw.Enabled)
        {
            text = (rawActive ? "Glove is sending raw sensor data - steps 1-3 apply." : (_session.RawModeProblem ?? "Asking the glove for raw data…"));
        }
        else if (_session.GloveCalibratedFingers != 0)
        {
            int? gloveCalibratedFingers = _session.GloveCalibratedFingers;
            if (gloveCalibratedFingers.HasValue)
            {
                int count = gloveCalibratedFingers.GetValueOrDefault();
                if (count < 5)
                {
                    handler = new DefaultInterpolatedStringHandler(107, 1);
                    handler.AppendLiteral("The glove holds this app's calibration for ");
                    handler.AppendFormatted(count);
                    handler.AppendLiteral(" of 5 fingers - the rest use its onboard one. Re-apply (step 4).");
                    text = handler.ToStringAndClear();
                    goto IL_00d8;
                }
            }
            text = "The glove does the maths with its own calibration (box below). Step 3 still fine-tunes the range.";
        }
        else
        {
            text = "The glove has no calibration from this app - it's using its own onboard one. Calibrate here in raw mode, then step 4 (Apply).";
        }
        goto IL_00d8;
        IL_00d8:
        processingStatusText.Text = (string)text;
        AppStepsPanel.IsEnabled = rawActive;
        AppStepsPanel.Opacity = (rawActive ? 1.0 : 0.5);
        ZeroStepPanel.IsEnabled = rawActive;
        ZeroStepPanel.Opacity = (rawActive ? 1.0 : 0.5);
        CalibrationVisual.ShowCircles = rawActive;
        for (int finger = 0; finger < 5; finger++)
        {
            CalibrationView.FingerState obj = CalibrationVisual.Fingers[finger];
            obj.Samples = (rawActive ? _session.Mixer.GetRecentSamples(finger, 600) : Array.Empty<(double, double)>());
            obj.Phase = raw.Phase[finger];
            obj.Calibration = ((raw.SinMax[finger] > raw.SinMin[finger] && raw.CosMax[finger] > raw.CosMin[finger]) ? new(double, double, double, double)?(((double)(raw.SinMin[finger] + raw.SinMax[finger]) / 2.0, (double)(raw.SinMax[finger] - raw.SinMin[finger]) / 2.0, (double)(raw.CosMin[finger] + raw.CosMax[finger]) / 2.0, (double)(raw.CosMax[finger] - raw.CosMin[finger]) / 2.0)) : null);
            obj.Curl = ((processed != null) ? new float?(processed.Curl[finger]) : null);
            obj.RawCurl = ((latestRaw != null) ? new float?(latestRaw.Curl[finger]) : null);
            ChannelSettings channel = _session.Settings.Curl[finger];
            CalibrationView.FingerState fingerState = obj;
            (float Min, float Max) tuple = _session.FullRange(finger);
            double fullMin = tuple.Min;
            double fullMax = tuple.Max;
            fingerState.FullMin = fullMin;
            obj.FullMax = fullMax;
            fingerState = obj;
            CalibrationView.FingerState fingerState2 = obj;
            if (!channel.Invert)
            {
                float min = channel.Min;
                float max = channel.Max;
                fullMax = min;
                fullMin = max;
                fingerState.Open = fullMax;
                fingerState2.Closed = fullMin;
            }
            else
            {
                float max2 = channel.Max;
                float max = channel.Min;
                fullMin = max2;
                fullMax = max;
                fingerState.Open = fullMin;
                fingerState2.Closed = fullMax;
            }
            string unit = (rawActive ? " turns" : "");
            string method = ((!rawActive) ? "" : (raw.LockSensorRange ? "\ncircle locked" : "\ncircle learning"));
            (float, float)? tuple2 = _session.AutoRangeProgress(finger);
            string rangeText;
            if (tuple2.HasValue)
            {
                (float, float) progress = tuple2.GetValueOrDefault();
                IFormatProvider invariantCulture = CultureInfo.InvariantCulture;
                IFormatProvider provider = invariantCulture;
                DefaultInterpolatedStringHandler handler2 = new DefaultInterpolatedStringHandler(13, 3, invariantCulture);
                handler2.AppendLiteral("capturing ");
                handler2.AppendFormatted(progress.Item1, "F2");
                handler2.AppendLiteral(" → ");
                handler2.AppendFormatted(progress.Item2, "F2");
                handler2.AppendFormatted(unit);
                rangeText = string.Create(provider, ref handler2);
            }
            else
            {
                IFormatProvider invariantCulture = CultureInfo.InvariantCulture;
                IFormatProvider provider2 = invariantCulture;
                handler = new DefaultInterpolatedStringHandler(9, 3, invariantCulture);
                handler.AppendLiteral("range ");
                handler.AppendFormatted(channel.Min, "F2");
                handler.AppendLiteral(" → ");
                handler.AppendFormatted(channel.Max, "F2");
                handler.AppendFormatted(unit);
                rangeText = string.Create(provider2, ref handler) + method;
            }
            obj.RangeText = rangeText;
        }
        CalibrationVisual.InvalidateVisual();
    }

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
            SplayView.FingerState obj = SplayVisual.Fingers[finger];
            bool hasSplay = raw?.HasSplay ?? false;
            obj.RawValue = (hasSplay ? new float?(raw.Splay[finger]) : null);
            obj.Output = (hasSplay ? ((processed != null) ? new float?(processed.Splay[finger]) : null) : null);
            obj.Min = channel.Min;
            obj.Max = channel.Max;
            obj.Center = channel.Center;
            obj.Capturing = _session.SplayCaptureProgress(finger);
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

    private void RefreshStatus()
    {
        LeftCard.Refresh();
        RightCard.Refresh();
        bool steamVr = _controller.SteamVr.IsConnected;
        SteamVrText.Text = (steamVr ? "SteamVR: connected" : (SteamVrService.IsSteamVrRunning() ? "SteamVR: starting…" : "SteamVR: not running"));
        SteamVrPill.Background = new SolidColorBrush(steamVr ? System.Windows.Media.Color.FromRgb(214, 245, 227) : System.Windows.Media.Color.FromRgb(227, 231, 237));
        (GloveFrame, GloveFrame)? latest = _session.History.Latest;
        HandView.Frame = latest?.Item2;
        HandView.Hand = _session.Hand;
        HandView.IsLive = _session.GloveLive;
        HandView.InvalidateVisual();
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
            StringBuilder builder = new StringBuilder();
            StringBuilder stringBuilder;
            IFormatProvider invariantCulture;
            StringBuilder.AppendInterpolatedStringHandler handler;
            for (int finger = 0; finger < 5; finger++)
            {
                stringBuilder = builder;
                StringBuilder stringBuilder2 = stringBuilder;
                invariantCulture = CultureInfo.InvariantCulture;
                IFormatProvider provider = invariantCulture;
                handler = new StringBuilder.AppendInterpolatedStringHandler(14, 3, stringBuilder, invariantCulture);
                handler.AppendFormatted<string>(GloveFrame.FingerNames[finger], -7);
                handler.AppendLiteral(" curl ");
                handler.AppendFormatted(frame.Curl[finger], 5, "F2");
                handler.AppendLiteral("  splay ");
                handler.AppendFormatted(frame.Splay[finger], 5, "F2");
                stringBuilder2.AppendLine(provider, ref handler);
            }
            stringBuilder = builder;
            StringBuilder stringBuilder3 = stringBuilder;
            invariantCulture = CultureInfo.InvariantCulture;
            IFormatProvider provider2 = invariantCulture;
            handler = new StringBuilder.AppendInterpolatedStringHandler(12, 2, stringBuilder, invariantCulture);
            handler.AppendLiteral("Joystick  ");
            handler.AppendFormatted(frame.JoystickX, 5, "F2");
            handler.AppendLiteral(", ");
            handler.AppendFormatted(frame.JoystickY, 5, "F2");
            stringBuilder3.AppendLine(provider2, ref handler);
            stringBuilder = builder;
            StringBuilder stringBuilder4 = stringBuilder;
            invariantCulture = CultureInfo.InvariantCulture;
            IFormatProvider provider3 = invariantCulture;
            handler = new StringBuilder.AppendInterpolatedStringHandler(18, 2, stringBuilder, invariantCulture);
            handler.AppendLiteral("Trigger   ");
            handler.AppendFormatted(frame.Trigger, 5, "F2");
            handler.AppendLiteral("   Grip ");
            handler.AppendFormatted(frame.Grip, "F2");
            stringBuilder4.AppendLine(provider3, ref handler);
            stringBuilder = builder;
            StringBuilder stringBuilder5 = stringBuilder;
            invariantCulture = CultureInfo.InvariantCulture;
            IFormatProvider provider4 = invariantCulture;
            handler = new StringBuilder.AppendInterpolatedStringHandler(10, 1, stringBuilder, invariantCulture);
            handler.AppendLiteral("Buttons   ");
            handler.AppendFormatted((frame.Buttons == GloveButtons.None) ? "-" : frame.Buttons.ToString());
            stringBuilder5.Append(provider4, ref handler);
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
            foreach (var (key, value2) in updates)
            {
                _controller.SteamVr.SetPoseSetting(key, value2);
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
        items.AddRange(_controller.SteamVr.Devices.Where(delegate(TrackedDeviceInfo device)
        {
            string serial = device.Serial;
            bool flag = ((serial == "LHR-E217CD00" || serial == "LHR-E217CD01") ? true : false);
            return !flag;
        }));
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
            for (int i = 0; i < pixels.Length; i += 4)
            {
                ref byte reference = ref pixels[i];
                ref byte reference2 = ref pixels[i + 2];
                byte b = pixels[i + 2];
                byte b2 = pixels[i];
                reference = b;
                reference2 = b2;
            }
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
