using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OpenGlovesHelper.Core;
using OpenGlovesHelper.Core.Driver;
using OpenGlovesHelper.Core.Session;

namespace OpenGlovesHelper.Controls;

/// <summary>Compact always-visible status for one hand: glove link, driver link, SteamVR device.</summary>
public sealed class HandCard : UserControl
{
    private static readonly Brush Good = Brush(0xD6, 0xF5, 0xE3);
    private static readonly Brush Warn = Brush(0xFD, 0xEF, 0xC7);
    private static readonly Brush Bad = Brush(0xFB, 0xDA, 0xD7);
    private static readonly Brush Neutral = Brush(0xE3, 0xE7, 0xED);

    private readonly TextBlock _title = new() { FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
    private readonly (Border Pill, TextBlock Text) _glovePill = MakePill();
    private readonly (Border Pill, TextBlock Text) _driverPill = MakePill();
    private readonly (Border Pill, TextBlock Text) _devicePill = MakePill();
    private readonly TextBlock _source = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _detail = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brush(0x6B, 0x74, 0x80), FontSize = 11.5 };
    private readonly Button _reconnect = new() { Content = "Reconnect" };

    private HandSession? _session;

    public HandCard()
    {
        var pills = new WrapPanel();
        pills.Children.Add(_glovePill.Pill);
        pills.Children.Add(_driverPill.Pill);
        pills.Children.Add(_devicePill.Pill);

        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(_reconnect);
        _reconnect.Click += (_, _) => _session?.Reconnect();

        var stack = new StackPanel();
        stack.Children.Add(_title);
        stack.Children.Add(pills);
        stack.Children.Add(_source);
        stack.Children.Add(_detail);
        stack.Children.Add(buttons);

        Content = new Border { Style = (Style)Application.Current.FindResource("Card"), Child = stack };
    }

    public void Bind(HandSession session)
    {
        _session = session;
        _title.Text = $"{session.Hand.ToDisplayName()} glove";
    }

    public void Refresh()
    {
        if (_session == null) return;
        var session = _session;
        var connection = session.Connection;

        switch (session.Status)
        {
            case GloveStatus.Streaming: SetPill(_glovePill, "Glove: streaming", Good); break;
            case GloveStatus.ConnectedNoData: SetPill(_glovePill, "Glove: connected, no data", Warn); break;
            case GloveStatus.Searching: SetPill(_glovePill, "Glove: searching", Warn); break;
            case GloveStatus.Error: SetPill(_glovePill, "Glove: error", Bad); break;
            default: SetPill(_glovePill, "Glove: off", Neutral); break;
        }

        switch (session.DriverLink.State)
        {
            case DriverLinkState.Connected: SetPill(_driverPill, "Driver: linked", Good); break;
            case DriverLinkState.Rejected: SetPill(_driverPill, "Driver: version mismatch", Bad); break;
            case DriverLinkState.Handshaking: SetPill(_driverPill, "Driver: handshaking", Warn); break;
            default: SetPill(_driverPill, "Driver: waiting for SteamVR", Neutral); break;
        }

        var status = session.DriverLink.LastStatus;
        if (session.DriverLink.State != DriverLinkState.Connected || status == null) SetPill(_devicePill, "In SteamVR: -", Neutral);
        else if (status.Value.HandLive != 0) SetPill(_devicePill, status.Value.TrackingReferenceIndex > 0 ? "In SteamVR: live" : "In SteamVR: live, no tracker", status.Value.TrackingReferenceIndex > 0 ? Good : Warn);
        else if (status.Value.DeviceAdded != 0) SetPill(_devicePill, "In SteamVR: disconnected", Warn);
        else SetPill(_devicePill, "In SteamVR: hidden (no glove)", Neutral);

        _source.Text = connection?.Description ?? "No glove source configured (Settings tab)";

        var metrics = session.Metrics;
        string detail = connection == null ? "" : $"{metrics.PacketsPerSecond} packets/s · {metrics.ParseErrors} bad";
        if (connection?.LastError != null && session.Status != GloveStatus.Streaming) detail += $"\n{connection.LastError}";
        _detail.Text = detail;
    }

    private static void SetPill((Border Pill, TextBlock Text) pill, string text, Brush background)
    {
        pill.Text.Text = text;
        pill.Pill.Background = background;
    }

    private static (Border, TextBlock) MakePill()
    {
        var text = new TextBlock { FontSize = 11.5 };
        var border = new Border { Style = (Style)Application.Current.FindResource("Pill"), Child = text };
        return (border, text);
    }

    private static SolidColorBrush Brush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
