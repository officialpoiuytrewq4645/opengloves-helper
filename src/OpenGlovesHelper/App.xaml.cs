using System;
using System.CodeDom.Compiler;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Threading;
using OpenGlovesHelper.Core;
using OpenGlovesHelper.Core.Connections;
using OpenGlovesHelper.Core.Settings;

namespace OpenGlovesHelper;

public partial class App : System.Windows.Application
{
    private const string InstanceMutexName = "Local\\OpenGlovesHelper.Instance";

    private const string ShowEventName = "Local\\OpenGlovesHelper.Show";

    private Mutex? _instanceMutex;

    private EventWaitHandle? _showEvent;

    private AppController? _controller;

    private MainWindow? _window;

    private NotifyIcon? _trayIcon;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (RunInstallCommand(e.Args) is { } exitCode)
        {
            Shutdown(exitCode);
            return;
        }

        _instanceMutex = new Mutex(initiallyOwned: true, "Local\\OpenGlovesHelper.Instance", out var isFirstInstance);
        if (!isFirstInstance)
        {
            try
            {
                EventWaitHandle.OpenExisting("Local\\OpenGlovesHelper.Show").Set();
            }
            catch
            {
            }
            Shutdown();
            return;
        }
        bool launchedBySteamVr = e.Args.Contains("--steamvr");
        bool forceHidden = e.Args.Contains("--hidden");
        Log.UseFile(Path.Combine(SettingsStore.DefaultDirectory, "helper.log"));
        base.DispatcherUnhandledException += delegate(object _, DispatcherUnhandledExceptionEventArgs args)
        {
            Log.Error($"Unhandled UI exception: {args.Exception}");
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += delegate(object _, UnhandledExceptionEventArgs args)
        {
            Log.Error($"Unhandled exception: {args.ExceptionObject}");
        };
        TaskScheduler.UnobservedTaskException += delegate(object? _, UnobservedTaskExceptionEventArgs args)
        {
            Log.Warn("Unobserved task exception: " + args.Exception.InnerException?.Message);
            args.SetObserved();
        };
        AppSettings settings = SettingsStore.Load();
        bool simulating = ApplyCommandLine(settings, e.Args);
        _controller = new AppController(settings, launchedBySteamVr, !simulating);
        _controller.SteamVrExited += delegate
        {
            base.Dispatcher.BeginInvoke((Action)delegate
            {
                if (_controller.LaunchedBySteamVr && _controller.Settings.ExitWithSteamVr)
                {
                    ExitApplication();
                }
            });
        };
        _controller.Start();
        ThemeService.Apply(settings.Theme);
        _window = new MainWindow(_controller);
        ThemeService.ApplyTitleBar(_window);
        // test hook: --leftmost-monitor puts the window on the leftmost screen (setup follows: it opens centred on it)
        if (e.Args.Contains("--leftmost-monitor")) MoveToLeftmostMonitor(_window);
        CreateTrayIcon();
        if (!settings.StartHiddenInTray && !forceHidden)
        {
            _window.Show();
            // first run: nothing set up yet -> open setup
            bool nothingConfigured = settings.Left.Connection == Core.Connections.ConnectionType.None && settings.Right.Connection == Core.Connections.ConnectionType.None;
            if (!simulating && nothingConfigured && !settings.Setup.Finished) SetupWindow.Open(_controller, _window, step: null);
            // test hook: --open-setup[=step] opens setup straight away (screenshots, UI checks)
            if (e.Args.FirstOrDefault(arg => arg.StartsWith("--open-setup", StringComparison.OrdinalIgnoreCase)) is { } openSetup)
                SetupWindow.Open(_controller, _window, int.TryParse(openSetup.Split('=').ElementAtOrDefault(1), out int step) ? step : null);
        }
        _showEvent = new EventWaitHandle(initialState: false, EventResetMode.AutoReset, "Local\\OpenGlovesHelper.Show");
        Thread thread = new Thread((ThreadStart)delegate
        {
            while (_showEvent.WaitOne())
            {
                base.Dispatcher.BeginInvoke(new Action(ShowWindow));
            }
        });
        thread.IsBackground = true;
        thread.Name = "Show listener";
        thread.Start();
    }

    private static bool ApplyCommandLine(AppSettings settings, string[] args)
    {
        bool overridden = false;
        // test hook: --serial=left:COM11 (not saved)
        foreach (string serialArgument in args.Where(arg => arg.StartsWith("--serial=", StringComparison.OrdinalIgnoreCase)))
        {
            string[] parts = serialArgument["--serial=".Length..].Split(':');
            if (parts.Length == 2)
            {
                HandSettings hand = parts[0].Equals("left", StringComparison.OrdinalIgnoreCase) ? settings.Left : settings.Right;
                hand.Connection = ConnectionType.Serial;
                hand.SerialPort = parts[1];
                Log.Info($"Test override: {parts[0]} glove on serial {parts[1]} (settings won't be saved this session)");
                overridden = true;
            }
        }
        string simulate = args.FirstOrDefault((string arg) => arg.StartsWith("--simulate", StringComparison.OrdinalIgnoreCase));
        if (simulate == null)
        {
            return overridden;
        }
        // --simulate[=left|right|both]: simulated gloves, settings not saved
        string which = simulate.Contains('=') ? simulate[(simulate.IndexOf('=') + 1)..] : "both";
        if (which is "left" or "both")
        {
            settings.Left.Connection = ConnectionType.Simulated;
        }
        if (which is "right" or "both")
        {
            settings.Right.Connection = ConnectionType.Simulated;
        }
        // test hook: --simulate-bars = finished values only (no raw mode) with force feedback, like a stock P4
        if (args.Contains("--simulate-bars"))
            foreach (var hand in new[] { settings.Left, settings.Right })
            {
                hand.Raw.Enabled = false;
                hand.ForceFeedbackEnabled = true;
            }
        Log.Info("Simulating gloves: " + which + " (settings won't be saved this session)");
        return true;
    }

    private void CreateTrayIcon()
    {
        ContextMenuStrip menu = new ContextMenuStrip();
        menu.Items.Add("Show", null, delegate
        {
            ShowWindow();
        });
        menu.Items.Add("Reconnect gloves", null, delegate
        {
            _controller?.Left.Reconnect();
            _controller?.Right.Reconnect();
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, delegate
        {
            ExitApplication();
        });
        _trayIcon = new NotifyIcon
        {
            Icon = CreateIcon(),
            Text = "OpenGloves Helper",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += delegate
        {
            ShowWindow();
        };
    }

    private static Icon CreateIcon()
    {
        using Bitmap bitmap = new Bitmap(32, 32);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);
            using SolidBrush palm = new SolidBrush(Color.FromArgb(47, 111, 235));
            graphics.FillEllipse(palm, 6, 14, 20, 16);
            for (int finger = 0; finger < 4; finger++)
            {
                graphics.FillRectangle(palm, 8f + (float)finger * 4.5f, 3f + Math.Abs((float)finger - 1.5f) * 2f, 3.5f, 14f);
            }
            graphics.FillRectangle(palm, 2f, 15f, 8f, 3.5f);
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }

    private void ShowWindow()
    {
        if (_window != null)
        {
            _window.Show();
            if (_window.WindowState == WindowState.Minimized)
            {
                _window.WindowState = WindowState.Normal;
            }
            _window.Activate();
        }
    }

    private void ExitApplication()
    {
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
        }
        _window?.ExitApplication();
        _controller?.Dispose();
        Log.Info("Helper exited");
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static void MoveToLeftmostMonitor(Window window)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.SourceInitialized += (_, _) =>
        {
            // screen coordinates are physical pixels: position through Win32 so mixed DPI screens don't matter
            var area = System.Windows.Forms.Screen.AllScreens.OrderBy(screen => screen.Bounds.X).First().WorkingArea;
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            SetWindowPos(handle, IntPtr.Zero, area.X + 40, area.Y + 40, 0, 0, NoSize | NoZOrder | NoActivate);
        };
    }

    private const uint NoSize = 0x0001, NoZOrder = 0x0004, NoActivate = 0x0010;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    /// <summary>
    /// Installer modes (no window): --register-driver "folder", --unregister-driver "folder", --disable-steam-opengloves.
    /// Each writes a line to %TEMP%\OpenGlovesHelper-install.log. Returns the exit code, or null for a normal start.
    /// </summary>
    private static int? RunInstallCommand(string[] args)
    {
        if (args.Length == 0 || args[0] is not ("--register-driver" or "--unregister-driver" or "--disable-steam-opengloves")) return null;
        string message;
        int code = 0;
        try
        {
            message = args[0] switch
            {
                "--register-driver" when args.Length > 1 => Core.SteamVr.SteamVrRegistration.RegisterDriver(args[1]),
                "--unregister-driver" when args.Length > 1 => Core.SteamVr.SteamVrRegistration.UnregisterDriver(args[1]),
                "--disable-steam-opengloves" => Core.SteamVr.SteamVrRegistration.DisableSteamOpenGloves(),
                _ => "missing folder argument",
            };
        }
        catch (Exception exception)
        {
            message = $"{args[0]} failed: {exception.Message}";
            code = 1;
        }

        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "OpenGlovesHelper-install.log"), $"{DateTime.Now:s} {message}{Environment.NewLine}");
        }
        catch
        {
            // the log is best effort
        }

        return code;
    }
}
