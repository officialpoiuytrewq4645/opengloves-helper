using Microsoft.Win32;

namespace OpenGlovesHelper.Core.Connections;

public enum SerialPortKind
{
    Unknown,
    Usb,       // a USB-serial chip (CH340, CP210x, FTDI, the ESP32-S3's own USB)
    Bluetooth, // a paired Bluetooth (classic) device's virtual port
}

public sealed record SerialPortInfo(string Name, SerialPortKind Kind, string Device)
{
    public override string ToString() => Kind switch
    {
        SerialPortKind.Usb => $"{Name}  (USB)",
        SerialPortKind.Bluetooth => $"{Name}  (Bluetooth)",
        _ => Name,
    };
}

/// <summary>
/// The computer's COM ports and what kind each is, from HKLM\HARDWARE\DEVICEMAP\SERIALCOMM - without opening any of
/// them (opening a port can reset an ESP32 through DTR/RTS).
/// </summary>
public static class SerialPortCatalog
{
    public static IReadOnlyList<SerialPortInfo> List()
    {
        var ports = new List<SerialPortInfo>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
            if (key != null)
                foreach (string device in key.GetValueNames())
                    if (key.GetValue(device) is string name)
                        ports.Add(new SerialPortInfo(name, Classify(device), device));
        }
        catch
        {
            // no registry access: fall back to the bare names below
        }

        foreach (string name in SerialGloveConnection.ListPorts())
            if (ports.All(port => port.Name != name))
                ports.Add(new SerialPortInfo(name, SerialPortKind.Unknown, ""));

        return ports.OrderBy(port => port.Kind == SerialPortKind.Usb ? 0 : port.Kind == SerialPortKind.Bluetooth ? 1 : 2)
            .ThenBy(port => port.Name.Length).ThenBy(port => port.Name).ToList();
    }

    public static SerialPortKind Classify(string device)
    {
        string lower = device.ToLowerInvariant();
        if (lower.Contains("bthmodem") || lower.Contains("bluetooth")) return SerialPortKind.Bluetooth;
        if (lower.Contains("usbser") || lower.Contains("silabser") || lower.Contains("ch341") || lower.Contains("ch340") || lower.Contains("vcp") || lower.Contains("ftdi") || lower.Contains("usb"))
            return SerialPortKind.Usb;
        return SerialPortKind.Unknown;
    }
}
