using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;

namespace OpenMix.Board;

/// <summary>Windows (WinRT GATT) transport for the physical DropMix board. Scans for the board by its card-service
/// UUID / name, connects, subscribes to notifications and implements the shared protocol layer declared in
/// DropMixBoard.Shared.cs (which also lives in this class): poll the slots, detect card add/remove, drive the LEDs,
/// read the battery and firmware, and relay the EQ button.
///
/// Wire protocol verified on hardware (see docs/BOARD.md).</summary>
public sealed partial class DropMixBoard
{
    private BluetoothLEDevice? _device;
    private GattCharacteristic? _reqOp, _dataTx, _opSts, _btnSts, _imdLed, _ledBrtSeq, _ledTime, _battery, _firmware;

    // ---- connection ------------------------------------------------------------

    /// <summary>Scan for a board and connect. Returns false on timeout.</summary>
    public async Task<bool> ConnectAsync(TimeSpan timeout, bool includeOta = false)
    {
        ConnectFailed = false;
        _ready = false;
        ulong address = await ScanForBoardAsync(timeout, includeOta).ConfigureAwait(false);
        if (address == 0) return false;
        var ready = ConnectToAsync(address);
        if (await Task.WhenAny(ready, Task.Delay(ReadyTimeout)).ConfigureAwait(false) != ready)
        {
            Log?.Invoke("BLE Connect: connection failed (not ready within 8 s)");
            ConnectFailed = true;
            try { _device?.Dispose(); } catch { }
            return false;
        }
        bool ok = await ready.ConfigureAwait(false);
        ConnectFailed = !ok;
        return ok;
    }

    async Task<bool> ConnectToAsync(ulong address)
    {
        _device = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
        if (_device == null) { Log?.Invoke("FromBluetoothAddressAsync returned null"); return false; }
        _device.ConnectionStatusChanged += (d, _) =>
        {
            Log?.Invoke($"link {d.ConnectionStatus}");
            if (d.ConnectionStatus == BluetoothConnectionStatus.Disconnected) MarkDisconnected();
        };
        await EnsurePairedAsync(_device).ConfigureAwait(false);
        // The app calls requestConnectionPriority(HIGH) after connecting; the Windows 11 equivalent is the
        // throughput-optimised connection interval, which keeps LED/poll writes from queueing.
        try
        {
            if (Windows.Foundation.Metadata.ApiInformation.IsMethodPresent("Windows.Devices.Bluetooth.BluetoothLEDevice", "RequestPreferredConnectionParameters"))
            {
                var r = _device.RequestPreferredConnectionParameters(BluetoothLEPreferredConnectionParameters.ThroughputOptimized);
                Log?.Invoke($"connection priority: {r.Status}");
            }
        }
        catch (Exception ex) { Log?.Invoke($"connection priority: {ex.Message}"); }

        var svcResult = await _device.GetGattServicesForUuidAsync(BoardUuids.Service, BluetoothCacheMode.Uncached);
        if (svcResult.Status != GattCommunicationStatus.Success || svcResult.Services.Count == 0)
        {
            Log?.Invoke($"card service not found ({svcResult.Status})");
            return false;
        }
        GattDeviceService svc = svcResult.Services[0];

        _reqOp     = await GetChar(svc, BoardUuids.ReqOp);
        _dataTx    = await GetChar(svc, BoardUuids.DataTx);
        _opSts     = await GetChar(svc, BoardUuids.OpSts);
        _btnSts    = await GetChar(svc, BoardUuids.BtnSts);
        _imdLed    = await GetChar(svc, BoardUuids.ImdLed);
        _ledBrtSeq = await GetChar(svc, BoardUuids.LedBrtSeq);
        _ledTime   = await GetChar(svc, BoardUuids.LedTime);

        if (_reqOp == null || _dataTx == null || _opSts == null)
        {
            Log?.Invoke("required characteristics missing");
            return false;
        }

        _dataTx.ValueChanged += (_, a) => OnDataTx(ToBytes(a.CharacteristicValue));
        await Subscribe(_dataTx);
        await Subscribe(_opSts!);
        if (_btnSts != null) { _btnSts.ValueChanged += (_, a) => OnButton(ToBytes(a.CharacteristicValue)); await Subscribe(_btnSts); }

        foreach (var (n, c) in new[] { ("REQ_OP", _reqOp), ("DATA_TX", _dataTx), ("OP_STS", _opSts), ("BTN_STS", _btnSts), ("IMD_LED", _imdLed), ("LED_BRT_SEQ", _ledBrtSeq), ("LED_TIME", _ledTime) })
            Trace?.Invoke($"{n}: {(c == null ? "missing" : c.CharacteristicProperties.ToString())}");
        _opSts.ValueChanged += (_, a) => OnOpSts(ToBytes(a.CharacteristicValue));

        await LoadDeviceInfoAsync();
        MarkConnected(_device.Name, FirmwareVersion);
        return true;
    }

    /// <summary>The board only allows bonded links. Pair from code (Just Works / confirm) so a
    /// console or headless host needs no trip to Windows Settings; already-paired boards skip this.</summary>
    private async Task EnsurePairedAsync(BluetoothLEDevice dev)
    {
        var pairing = dev.DeviceInformation.Pairing;
        if (pairing.IsPaired) { Log?.Invoke("already paired"); return; }
        if (!pairing.CanPair) { Log?.Invoke("board reports it cannot pair; trying unpaired"); return; }
        Log?.Invoke("pairing...");
        var custom = pairing.Custom;
        void OnReq(DeviceInformationCustomPairing s, DevicePairingRequestedEventArgs e) => e.Accept();
        custom.PairingRequested += OnReq;
        try
        {
            var r = await custom.PairAsync(DevicePairingKinds.ConfirmOnly | DevicePairingKinds.None, DevicePairingProtectionLevel.Encryption);
            if (r.Status != DevicePairingResultStatus.Paired && r.Status != DevicePairingResultStatus.AlreadyPaired)
                r = await custom.PairAsync(DevicePairingKinds.ConfirmOnly | DevicePairingKinds.None, DevicePairingProtectionLevel.None);
            Log?.Invoke($"pairing: {r.Status}");
        }
        finally { custom.PairingRequested -= OnReq; }
    }

    private async Task<ulong> ScanForBoardAsync(TimeSpan timeout, bool includeOta)
    {
        var tcs = new TaskCompletionSource<ulong>();
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        void OnReceived(BluetoothLEAdvertisementWatcher w, BluetoothLEAdvertisementReceivedEventArgs e)
        {
            bool hasService = e.Advertisement.ServiceUuids.Contains(BoardUuids.Service);
            string name = e.Advertisement.LocalName ?? "";
            bool nameOk = name.StartsWith(BoardUuids.NamePrefix, StringComparison.OrdinalIgnoreCase)
                          || (includeOta && name == BoardUuids.OtaName);
            if (hasService || nameOk)
            {
                if (!IgnoreRssi && e.RawSignalStrengthInDBm < RssiThreshold) { OutOfRange?.Invoke(e.RawSignalStrengthInDBm); return; }
                Log?.Invoke($"found '{name}' ({e.BluetoothAddress:X12}, rssi {e.RawSignalStrengthInDBm})");
                tcs.TrySetResult(e.BluetoothAddress);
            }
        }
        watcher.Received += OnReceived;
        watcher.Start();
        try
        {
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout)).ConfigureAwait(false);
            return done == tcs.Task ? tcs.Task.Result : 0UL;
        }
        finally { watcher.Received -= OnReceived; watcher.Stop(); }
    }

    private static async Task<GattCharacteristic?> GetChar(GattDeviceService svc, Guid uuid)
    {
        var r = await svc.GetCharacteristicsForUuidAsync(uuid, BluetoothCacheMode.Uncached);
        return r.Status == GattCommunicationStatus.Success && r.Characteristics.Count > 0
            ? r.Characteristics[0] : null;
    }

    private async Task Subscribe(GattCharacteristic c)
    {
        var kind = c.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify)
            ? GattClientCharacteristicConfigurationDescriptorValue.Notify
            : GattClientCharacteristicConfigurationDescriptorValue.Indicate;
        var st = await c.WriteClientCharacteristicConfigurationDescriptorAsync(kind);
        if (st != GattCommunicationStatus.Success) Log?.Invoke($"subscribe {c.Uuid}: {st}");
    }

    private async Task LoadDeviceInfoAsync()
    {
        if (_device == null) return;
        var dis = await _device.GetGattServicesForUuidAsync(BoardUuids.DeviceInfoService);
        if (dis.Status == GattCommunicationStatus.Success && dis.Services.Count > 0)
        {
            _firmware = await GetChar(dis.Services[0], BoardUuids.FirmwareRevision);
            if (_firmware != null)
            {
                var rd = await _firmware.ReadValueAsync(BluetoothCacheMode.Uncached);
                if (rd.Status == GattCommunicationStatus.Success)
                    FirmwareVersion = DataReader.FromBuffer(rd.Value).ReadString(rd.Value.Length);
            }
        }
        var bat = await _device.GetGattServicesForUuidAsync(BoardUuids.BatteryService);
        if (bat.Status == GattCommunicationStatus.Success && bat.Services.Count > 0)
            _battery = await GetChar(bat.Services[0], BoardUuids.BatteryLevel);
    }

    // ---- transport contract (see DropMixBoard.Shared.cs) -------------------------

    private GattCharacteristic? Char(BoardCharacteristic which) => which switch
    {
        BoardCharacteristic.ReqOp => _reqOp,
        BoardCharacteristic.OpSts => _opSts,
        BoardCharacteristic.BtnSts => _btnSts,
        BoardCharacteristic.ImdLed => _imdLed,
        BoardCharacteristic.LedBrtSeq => _ledBrtSeq,
        BoardCharacteristic.LedTime => _ledTime,
        BoardCharacteristic.Battery => _battery,
    };

    private bool HasCharacteristic(BoardCharacteristic which) => Char(which) != null;

    private async Task WriteAsync(BoardCharacteristic which, byte[] data)
    {
        var c = Char(which) ?? throw new IOException($"write {which}: characteristic not available");
        IBuffer buf = CryptographicBuffer.CreateFromByteArray(data);
        var opt = c.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Write)
            ? GattWriteOption.WriteWithResponse : GattWriteOption.WriteWithoutResponse;
        Trace?.Invoke($"tx {c.Uuid.ToString()[..8]} {Hex(data)}");
        var r = await c.WriteValueWithResultAsync(buf, opt);
        if (r.Status != GattCommunicationStatus.Success)
            throw new IOException($"write {c.Uuid.ToString()[..8]}: {r.Status}{(r.ProtocolError is byte e ? $" (0x{e:X2})" : "")}");
    }

    private async Task<byte[]?> ReadAsync(BoardCharacteristic which)
    {
        var c = Char(which);
        if (c == null) return null;
        var rd = await c.ReadValueAsync(BluetoothCacheMode.Uncached);
        return rd.Status == GattCommunicationStatus.Success && rd.Value.Length > 0 ? ToBytes(rd.Value) : null;
    }

    private static byte[] ToBytes(IBuffer buffer)
    {
        CryptographicBuffer.CopyToByteArray(buffer, out byte[] bytes);
        return bytes ?? Array.Empty<byte>();
    }

    public async ValueTask DisposeAsync()
    {
        try { _ready = false; _device?.Dispose(); }
        catch { /* ignore */ }
        await Task.CompletedTask;
    }
}
