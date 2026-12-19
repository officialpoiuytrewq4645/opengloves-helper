using System;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace OpenGlovesHelper.Core.Connections;

/// <summary>
/// Bluetooth LE glove using the Nordic UART service, as in the lucidgloves NimBLE firmware (replaces GloveBridge).
/// Unlike GloveBridge it notices disconnects (ConnectionStatusChanged + a data timeout) and rescans on its own,
/// and it never scans while a connection attempt is in progress.
/// </summary>
public sealed class BleGloveConnection : GloveConnectionBase
{
    public static readonly Guid ServiceUuid = Guid.Parse("6E400001-B5A3-F393-E0A9-E50E24DCCA9E");

    public static readonly Guid RxCharacteristicUuid = Guid.Parse("6E400002-B5A3-F393-E0A9-E50E24DCCA9E"); // host -> glove

    public static readonly Guid TxCharacteristicUuid = Guid.Parse("6E400003-B5A3-F393-E0A9-E50E24DCCA9E"); // glove -> host (notify)

    private static readonly TimeSpan ScanTimeout = TimeSpan.FromSeconds(6.0);

    private static readonly TimeSpan DataTimeout = TimeSpan.FromSeconds(3.0);

    private readonly string _deviceName;

    private readonly LineAssembler _assembler = new LineAssembler();

    private readonly object _deviceLock = new object();

    private CancellationTokenSource? _cancellation;

    private Task? _task;

    private BluetoothLEDevice? _device;

    private GattDeviceService? _service;

    private GattCharacteristic? _rx;

    private GattCharacteristic? _tx;

    private volatile bool _linkLost;

    private long _lastDataTicks;

    public override ConnectionType Type => ConnectionType.BluetoothLe;

    public override string Description => "BLE \"" + _deviceName + "\"" + ((MaxPduSize > 0) ? $" (PDU {MaxPduSize})" : "");

    public int MaxPduSize { get; private set; }

    public BleGloveConnection(string deviceName)
    {
        _deviceName = deviceName;
    }

    public override void Start()
    {
        if (_task == null)
        {
            _cancellation = new CancellationTokenSource();
            _task = Task.Run(() => RunAsync(_cancellation.Token));
        }
    }

    public override void Stop()
    {
        _cancellation?.Cancel();
        try
        {
            _task?.Wait(3000);
        }
        catch (AggregateException)
        {
        }
        _task = null;
        _cancellation?.Dispose();
        _cancellation = null;
        TearDown();
        SetState(ConnectionState.Stopped);
    }

    public override void Reconnect()
    {
        _linkLost = true;
    }

    public override bool Write(string data)
    {
        GattCharacteristic rx;
        lock (_deviceLock)
        {
            rx = _rx;
        }
        if (rx == null)
        {
            return false;
        }
        try
        {
            byte[] bytes = System.Text.Encoding.ASCII.GetBytes(data);
            return rx.WriteValueAsync(bytes.AsBuffer(), GattWriteOption.WriteWithoutResponse).AsTask().Wait(500);
        }
        catch
        {
            return false;
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                SetState(ConnectionState.Searching);
                ulong? address = await ScanAsync(token);
                if (!address.HasValue)
                {
                    SetState(ConnectionState.Searching, "\"" + _deviceName + "\" not found (is it powered and advertising?)");
                    await Task.Delay(1000, token);
                    continue;
                }
                base.LastError = null;
                SetState(ConnectionState.Connecting);
                if (!(await ConnectAsync(address.Value)))
                {
                    TearDown();
                    await Task.Delay(2000, token);
                    continue;
                }
                base.LastError = null;
                SetState(ConnectionState.Connected);
                while (!token.IsCancellationRequested && !_linkLost)
                {
                    await Task.Delay(250, token);
                    TimeSpan silence = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastDataTicks));
                    if (silence > DataTimeout)
                    {
                        SetState(ConnectionState.Error, $"No data for {silence.TotalSeconds:F0}s, reconnecting");
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception exception)
            {
                string message = (string.IsNullOrWhiteSpace(exception.Message) ? "(no message)" : exception.Message.Trim());
                SetState(ConnectionState.Error, $"{exception.GetType().Name} 0x{exception.HResult:X8} {message}");
            }
            TearDown();
            if (!token.IsCancellationRequested)
            {
                await Task.Delay(1000, token).ContinueWith(delegate
                {
                });
            }
        }
    }

    private async Task<ulong?> ScanAsync(CancellationToken token)
    {
        TaskCompletionSource<ulong> found = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        BluetoothLEAdvertisementWatcher watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active
        };
        watcher.Received += delegate(BluetoothLEAdvertisementWatcher _, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            if (string.Equals(args.Advertisement.LocalName, _deviceName, StringComparison.OrdinalIgnoreCase))
            {
                found.TrySetResult(args.BluetoothAddress);
            }
        };
        watcher.Start();
        try
        {
            return (await Task.WhenAny(found.Task, Task.Delay(ScanTimeout, token)) == found.Task) ? new ulong?(found.Task.Result) : null;
        }
        finally
        {
            watcher.Stop();
        }
    }

    private async Task<bool> ConnectAsync(ulong address)
    {
        BluetoothLEDevice device = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
        if (device == null)
        {
            base.LastError = "Could not open the BLE device";
            return false;
        }
        GattDeviceServicesResult servicesResult = await device.GetGattServicesAsync(BluetoothCacheMode.Uncached);
        GattDeviceService service = ((servicesResult.Status == GattCommunicationStatus.Success) ? servicesResult.Services.FirstOrDefault((GattDeviceService candidate) => candidate.Uuid == ServiceUuid) : null);
        if (service == null)
        {
            base.LastError = $"UART service not found ({servicesResult.Status}, {servicesResult.Services.Count} services)";
            foreach (GattDeviceService service2 in servicesResult.Services)
            {
                service2.Dispose();
            }
            device.Dispose();
            return false;
        }
        foreach (GattDeviceService item in servicesResult.Services.Where((GattDeviceService candidate) => candidate != service))
        {
            item.Dispose();
        }
        GattCharacteristicsResult characteristicsResult = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
        GattCharacteristic tx = characteristicsResult.Characteristics.FirstOrDefault((GattCharacteristic candidate) => candidate.Uuid == TxCharacteristicUuid);
        GattCharacteristic rx = characteristicsResult.Characteristics.FirstOrDefault((GattCharacteristic candidate) => candidate.Uuid == RxCharacteristicUuid);
        if (tx == null)
        {
            base.LastError = $"TX characteristic not found ({characteristicsResult.Status})";
            service.Dispose();
            device.Dispose();
            return false;
        }
        _assembler.Reset();
        _linkLost = false;
        Interlocked.Exchange(ref _lastDataTicks, DateTime.UtcNow.Ticks);
        tx.ValueChanged += OnValueChanged;
        GattCommunicationStatus notifyStatus = await tx.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
        if (notifyStatus != 0)
        {
            base.LastError = $"Could not subscribe to notifications ({notifyStatus})";
            tx.ValueChanged -= OnValueChanged;
            service.Dispose();
            device.Dispose();
            return false;
        }
        device.ConnectionStatusChanged += OnConnectionStatusChanged;
        try
        {
            MaxPduSize = (await GattSession.FromDeviceIdAsync(device.BluetoothDeviceId)).MaxPduSize;
        }
        catch
        {
            MaxPduSize = 0;
        }
        lock (_deviceLock)
        {
            _device = device;
            _service = service;
            _tx = tx;
            _rx = rx;
        }
        return true;
    }

    private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
        {
            _linkLost = true;
        }
    }

    private void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        Interlocked.Exchange(ref _lastDataTicks, DateTime.UtcNow.Ticks);
        DataReader dataReader = DataReader.FromBuffer(args.CharacteristicValue);
        byte[] bytes = new byte[dataReader.UnconsumedBufferLength];
        dataReader.ReadBytes(bytes);
        string text = System.Text.Encoding.ASCII.GetString(bytes);
        if (!text.Contains('\n'))
        {
            text += "\n";
        }
        _assembler.Append(text, base.RaiseLine);
    }

    private void TearDown()
    {
        BluetoothLEDevice device;
        GattDeviceService service;
        GattCharacteristic tx;
        lock (_deviceLock)
        {
            device = _device;
            service = _service;
            tx = _tx;
            _device = null;
            _service = null;
            _tx = null;
            _rx = null;
        }
        if (tx != null)
        {
            tx.ValueChanged -= OnValueChanged;
        }
        if (device != null)
        {
            device.ConnectionStatusChanged -= OnConnectionStatusChanged;
        }
        service?.Dispose();
        device?.Dispose();
        MaxPduSize = 0;
    }
}
