using System.IO.Ports;

namespace OpenGlovesHelper.Core.Connections;

/// <summary>
/// USB serial (or a Windows COM port created for a paired Bluetooth SPP device).
/// DTR and RTS default to deasserted so ESP32 auto-reset circuits don't reset or bootloader the board on open
/// (boards with native USB CDC may need DTR asserted to send anything - it's a setting).
/// </summary>
public sealed class SerialGloveConnection : GloveConnectionBase
{
    private readonly string _portName;
    private readonly int _baudRate;
    private readonly bool _assertDtr;
    private readonly bool _assertRts;
    private readonly LineAssembler _assembler = new();
    private readonly object _portLock = new();

    private SerialPort? _port;
    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _reconnectRequested;

    public SerialGloveConnection(string portName, int baudRate = 115200, bool assertDtr = false, bool assertRts = false)
    {
        _portName = portName;
        _baudRate = baudRate;
        _assertDtr = assertDtr;
        _assertRts = assertRts;
    }

    public override ConnectionType Type => ConnectionType.Serial;
    public override string Description => $"Serial {_portName} @ {_baudRate}";

    public static string[] ListPorts() => SerialPort.GetPortNames().OrderBy(name => name.Length).ThenBy(name => name).ToArray();

    public override void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = $"Serial {_portName}" };
        _thread.Start();
    }

    public override void Stop()
    {
        _running = false;
        ClosePort();
        _thread?.Join(2000);
        _thread = null;
        SetState(ConnectionState.Stopped);
    }

    public override void Reconnect()
    {
        _reconnectRequested = true;
        ClosePort();
    }

    public override bool Write(string data)
    {
        lock (_portLock)
        {
            if (_port is not { IsOpen: true }) return false;
            try
            {
                _port.Write(data);
                return true;
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    private void Run()
    {
        var buffer = new char[512];

        while (_running)
        {
            if (string.IsNullOrWhiteSpace(_portName))
            {
                SetState(ConnectionState.Error, "No COM port selected");
                Thread.Sleep(1000);
                continue;
            }

            SetState(ConnectionState.Connecting);
            SerialPort port;
            try
            {
                port = new SerialPort(_portName, _baudRate)
                {
                    DtrEnable = _assertDtr,
                    RtsEnable = _assertRts,
                    ReadTimeout = 1000,
                    WriteTimeout = 200,
                    Encoding = System.Text.Encoding.ASCII,
                };
                port.Open();
                port.DiscardInBuffer();
            }
            catch (Exception exception)
            {
                SetState(ConnectionState.Searching, $"{_portName}: {exception.Message}");
                Thread.Sleep(1500);
                continue;
            }

            lock (_portLock) _port = port;
            _assembler.Reset();
            _reconnectRequested = false;
            LastError = null;
            SetState(ConnectionState.Connected);

            try
            {
                while (_running && !_reconnectRequested)
                {
                    int count;
                    try
                    {
                        count = port.Read(buffer, 0, buffer.Length);
                    }
                    catch (TimeoutException)
                    {
                        continue; // connected but quiet; staleness is tracked by the session
                    }

                    if (count > 0) _assembler.Append(buffer.AsSpan(0, count), RaiseLine);
                }
            }
            catch (Exception exception)
            {
                if (_running && !_reconnectRequested) SetState(ConnectionState.Error, $"{_portName}: {exception.Message}");
            }

            ClosePort();
            if (_running) Thread.Sleep(500);
        }
    }

    private void ClosePort()
    {
        SerialPort? port;
        lock (_portLock)
        {
            port = _port;
            _port = null;
        }

        if (port == null) return;
        try
        {
            port.Close();
        }
        catch
        {
            // closing a yanked device can throw; nothing useful to do
        }
        port.Dispose();
    }
}
