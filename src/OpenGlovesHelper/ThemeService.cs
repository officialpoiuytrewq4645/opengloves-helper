using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using OpenGlovesHelper.Controls;
using OpenGlovesHelper.Core.Settings;
using Wpf.Ui.Appearance;

namespace OpenGlovesHelper;

/// <summary>Switches the whole app between dark and light: WPF-UI control styles, the drawn views' palette, title bars.</summary>
public static class ThemeService
{
    public static AppTheme Current { get; private set; } = AppTheme.Dark;

    public static void Apply(AppTheme theme)
    {
        Current = theme;
        ApplicationThemeManager.Apply(theme == AppTheme.Dark ? ApplicationTheme.Dark : ApplicationTheme.Light);
        Palette.Apply(dark: theme == AppTheme.Dark);
        foreach (Window window in Application.Current.Windows) ApplyTitleBar(window);
    }

    /// <summary>Dark/light window title bar (Windows 10 20H1+ / 11). Call once the window has a handle (SourceInitialized).</summary>
    public static void ApplyTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            window.SourceInitialized -= OnSourceInitialized;
            window.SourceInitialized += OnSourceInitialized;
            return;
        }

        int dark = Current == AppTheme.Dark ? 1 : 0;
        DwmSetWindowAttribute(handle, ImmersiveDarkMode, ref dark, sizeof(int));
    }

    private static void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (sender is Window window) ApplyTitleBar(window);
    }

    private const int ImmersiveDarkMode = 20; // DWMWA_USE_IMMERSIVE_DARK_MODE

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
