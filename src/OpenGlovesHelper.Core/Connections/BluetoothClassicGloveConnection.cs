using System.Net.Sockets;
using InTheHand.Net.Bluetooth;
using InTheHand.Net.Sockets;

namespace OpenGlovesHelper.Core.Connections;

/// <summary>
/// Classic Bluetooth (SPP / RFCOMM) glove found by its paired device name, e.g. "lucidgloves-left" -
/// the same lookup the original driver's Bluetooth mode did.
/// </summary>
public sealed class BluetoothClassicGloveConnection : GloveConnectionBase
{
    private readonly string _deviceName;
    private readonly LineAssembler _assembler = new();
    private readonly object _clientLock = new();

    private BluetoothClient? _client;
    private Stream? _stream;
    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _reconnectRequested;

    public BluetoothClassicGloveConnection(string deviceName)
    {
        _deviceName = deviceName;
    }

    public override ConnectionType Type => ConnectionType.BluetoothClassic;
    public override string Description => $"Bluetooth \"{_deviceName}\"";

    public static string[] ListPairedDevices()
    {
        try
        {
            using var client = new BluetoothClient();
            return client.PairedDevices.Select(device => device.DeviceName).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct().ToArray();
        }
        catch
        {
            return [];
        }
    }

    public override void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = $"Bluetooth {_deviceName}" };
        _thread.Start();
    }

    public override void Stop()
    {
        _running = false;
        Close();
        _thread?.Join(3000);
        _thread = null;
        SetState(ConnectionState.Stopped);
    }

    public override void Reconnect()
    {
        _reconnectRequested = true;
        Close();
    }

    public override bool Write(string data)
    {
        lock (_clientLock)
        {
            if (_stream == null) return false;
            try
            {
                var bytes = System.Text.Encoding.ASCII.GetBytes(data);
                _stream.Write(bytes, 0, bytes.Length);
                return true;
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
            {
                return false;
            }
        }
    }

    private void Run()
    {
        var buffer = new byte[512];
        var chars = new char[512];

        while (_running)
        {
            SetState(ConnectionState.Searching);
            BluetoothClient client;
            try
            {
                client = new BluetoothClient();
                var device = client.PairedDevices.FirstOrDefault(info => string.Equals(info.DeviceName, _deviceName, StringComparison.OrdinalIgnoreCase));
                if (device == null)
                {
                    client.Dispose();
                    SetState(ConnectionState.Searching, $"\"{_deviceName}\" is not paired with this PC");
                    Thread.Sleep(3000);
                    continue;
                }

                SetState(ConnectionState.Connecting);
                client.Connect(device.DeviceAddress, BluetoothService.SerialPort);
            }
            catch (Exception exception)
            {
                SetState(ConnectionState.Searching, $"Connect failed: {exception.Message}");
                Thread.Sleep(3000);
                continue;
            }

            Stream stream = client.GetStream();
            lock (_clientLock)
            {
                _client = client;
                _stream = stream;
            }

            _assembler.Reset();
            _reconnectRequested = false;
            LastError = null;
            SetState(ConnectionState.Connected);

            try
            {
                while (_running && !_reconnectRequested)
                {
                    int count = stream.Read(buffer, 0, buffer.Length);
                    if (count <= 0) throw new IOException("Bluetooth link closed");

                    int charCount = System.Text.Encoding.ASCII.GetChars(buffer, 0, count, chars, 0);
                    _assembler.Append(chars.AsSpan(0, charCount), RaiseLine);
                }
            }
            catch (Exception exception)
            {
                if (_running && !_reconnectRequested) SetState(ConnectionState.Error, exception.Message);
            }

            Close();
            if (_running) Thread.Sleep(1000);
        }
    }

    private void Close()
    {
        BluetoothClient? client;
        Stream? stream;
        lock (_clientLock)
        {
            client = _client;
            stream = _stream;
            _client = null;
            _stream = null;
        }

        try
        {
            stream?.Dispose();
            client?.Dispose();
        }
        catch
        {
            // tearing down a dead link can throw
        }
    }
}
