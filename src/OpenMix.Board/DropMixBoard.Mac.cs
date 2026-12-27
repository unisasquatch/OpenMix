using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace OpenMix.Board;

/// <summary>macOS (CoreBluetooth) transport for the physical DropMix board. The GATT link runs in a small helper app
/// (Mac/ble-helper.swift, built as ble-helper.app); this partial class launches it through LaunchServices, talks to
/// it over a Unix domain socket (newline-delimited JSON) and maps its events onto the shared protocol layer in
/// DropMixBoard.Shared.cs.</summary>
public sealed partial class DropMixBoard
{
    private HelperConnection? _helper;
    private TaskCompletionSource<JsonElement?>? _scanTcs;
    private TaskCompletionSource<bool>? _connectTcs;
    private readonly Dictionary<int, TaskCompletionSource<JsonElement?>> _replies = new();   // write_done / read_done by request id
    private int _nextId;
    private Dictionary<string, int> _charProps = new();   // characteristic name → GATT properties bitmask (replaced on connect)

    // ---- connection ------------------------------------------------------------

    /// <summary>Scan for a board and connect. Returns false on timeout. <paramref name="includeOta"/> is part of the
    /// shared signature; the helper matches the DropMix name prefix, which already covers "Dropmix OTA".</summary>
    public async Task<bool> ConnectAsync(TimeSpan timeout, bool includeOta = false)
    {
        ConnectFailed = false;
        _ready = false;
        await CloseHelperAsync().ConfigureAwait(false);

        HelperConnection helper;
        try { helper = await HelperConnection.StartAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false); }
        catch (Exception ex) { Log?.Invoke($"Bluetooth helper: {ex.Message}"); ConnectFailed = true; return false; }
        _helper = helper;
        helper.Message += OnHelperMessage;
        helper.Closed += OnHelperClosed;

        // scan: the helper reports weak boards (OutOfRange) and the first acceptable one ("found")
        var scanTcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _scanTcs = scanTcs;
        helper.Send(new { cmd = "scan", timeout = timeout.TotalSeconds, rssiThreshold = RssiThreshold, ignoreRssi = IgnoreRssi });
        var scanWait = await Task.WhenAny(scanTcs.Task, Task.Delay(timeout + TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        _scanTcs = null;
        if (scanWait != scanTcs.Task || scanTcs.Task.Result is not { } found) return false;

        string id = Str(found, "id") ?? "";
        int rssi = found.TryGetProperty("rssi", out var rv) ? rv.GetInt32() : 0;
        Log?.Invoke($"found '{Str(found, "name") ?? ""}' ({id}, rssi {rssi})");

        var connectTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _connectTcs = connectTcs;
        helper.Send(new { cmd = "connect", id });
        var ready = connectTcs.Task;
        if (await Task.WhenAny(ready, Task.Delay(ReadyTimeout)).ConfigureAwait(false) != ready)
        {
            Log?.Invoke("BLE Connect: connection failed (not ready within 8 s)");
            ConnectFailed = true;
            _connectTcs = null;
            try { helper.Send(new { cmd = "disconnect" }); } catch { }
            return false;
        }
        _connectTcs = null;
        bool ok = ready.Result;
        ConnectFailed = !ok;
        return ok;
    }

    private void OnHelperMessage(JsonElement m)
    {
        switch (Str(m, "event"))
        {
            case "log":
                if (Str(m, "msg") is { Length: > 0 } msg) Log?.Invoke(msg);
                break;
            case "scan_out_of_range":
                if (m.TryGetProperty("rssi", out var rv)) OutOfRange?.Invoke((short)rv.GetInt32());
                break;
            case "found":
                _scanTcs?.TrySetResult(m);
                break;
            case "scan_timeout":
                _scanTcs?.TrySetResult(null);
                break;
            case "scan_failed":
                Log?.Invoke(Str(m, "error") ?? "scan failed");
                _scanTcs?.TrySetResult(null);
                break;
            case "connected":
                {
                    var props = new Dictionary<string, int>();
                    if (m.TryGetProperty("chars", out var chars) && chars.ValueKind == JsonValueKind.Object)
                        foreach (var p in chars.EnumerateObject()) if (p.Value.TryGetInt32(out var v)) props[p.Name] = v;
                    _charProps = props;
                    Trace?.Invoke("chars: " + string.Join(", ", props.OrderBy(p => p.Key).Select(p => $"{p.Key}={PropsText(p.Value)}")));
                    MarkConnected(Str(m, "name"), Str(m, "firmware") is { Length: > 0 } fw ? fw : null);
                    _connectTcs?.TrySetResult(true);
                    break;
                }
            case "connect_failed":
                Log?.Invoke(Str(m, "error") ?? "connection failed");
                _connectTcs?.TrySetResult(false);
                break;
            case "disconnected":
                MarkDisconnected();
                break;
            case "notify":
                {
                    byte[] raw;
                    try { raw = Convert.FromHexString(Str(m, "hex") ?? ""); } catch { break; }
                    switch (Str(m, "char"))
                    {
                        case "data_tx": OnDataTx(raw); break;
                        case "op_sts": OnOpSts(raw); break;
                        case "btn_sts": OnButton(raw); break;
                    }
                    break;
                }
            case "write_done":
            case "read_done":
                if (m.TryGetProperty("id", out var idv) && idv.TryGetInt32(out int rid))
                {
                    TaskCompletionSource<JsonElement?>? tcs;
                    lock (_replies) _replies.TryGetValue(rid, out tcs);
                    tcs?.TrySetResult(m);
                }
                break;
        }
    }

    private void OnHelperClosed()
    {
        _scanTcs?.TrySetResult(null);
        _connectTcs?.TrySetResult(false);
        lock (_replies) foreach (var t in _replies.Values) t.TrySetResult(null);
        MarkDisconnected();
    }

    private static string? Str(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool True(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>GATT property bitmask (CoreBluetooth raw values) → names, for the traffic trace.</summary>
    private static string PropsText(int props) =>
        string.Join(", ", new[] { (1, "Broadcast"), (2, "Read"), (4, "WriteWithoutResponse"), (8, "Write"), (16, "Notify"), (32, "Indicate"), (64, "AuthenticatedSignedWrites"), (128, "ExtendedProperties") }
            .Where(b => (props & b.Item1) != 0).Select(b => b.Item2).DefaultIfEmpty("None"));

    // ---- transport contract (see DropMixBoard.Shared.cs) -------------------------

    private static string CharName(BoardCharacteristic which) => which switch
    {
        BoardCharacteristic.ReqOp => "req_op",
        BoardCharacteristic.OpSts => "op_sts",
        BoardCharacteristic.BtnSts => "btn_sts",
        BoardCharacteristic.ImdLed => "imd_led",
        BoardCharacteristic.LedBrtSeq => "led_brt_seq",
        BoardCharacteristic.LedTime => "led_time",
        BoardCharacteristic.Battery => "battery",
    };

    private bool HasCharacteristic(BoardCharacteristic which) => _ready && _charProps.ContainsKey(CharName(which));

    private async Task WriteAsync(BoardCharacteristic which, byte[] data)
    {
        string name = CharName(which), hex = Convert.ToHexString(data);
        if (_helper == null || !_ready) throw new IOException($"write {name}: not connected");
        Trace?.Invoke($"tx {name} {hex}");
        var r = await AskHelperAsync(id => new { cmd = "write", id, @char = name, hex }, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (r is not { } resp) throw new IOException($"write {name}: Bluetooth helper closed");
        if (!True(resp, "ok")) throw new IOException($"write {name}: {Str(resp, "error") ?? "failed"}");
    }

    private async Task<byte[]?> ReadAsync(BoardCharacteristic which)
    {
        if (!HasCharacteristic(which)) return null;
        var r = await AskHelperAsync(id => new { cmd = "read", id, @char = CharName(which) }, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (r is not { } resp || !True(resp, "ok")) return null;
        try { return Convert.FromHexString(Str(resp, "hex") ?? ""); } catch { return null; }
    }

    /// <summary>Send one request with a fresh id and wait for the helper's matching reply (write_done / read_done).</summary>
    private async Task<JsonElement?> AskHelperAsync(Func<int, object> makePayload, TimeSpan timeout)
    {
        var helper = _helper ?? throw new IOException("not connected to the Bluetooth helper");
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_replies) _replies[id] = tcs;
        try
        {
            helper.Send(makePayload(id));
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout)).ConfigureAwait(false);
            return done == tcs.Task ? tcs.Task.Result : null;
        }
        finally { lock (_replies) _replies.Remove(id); }
    }

    private async Task CloseHelperAsync()
    {
        var helper = _helper;
        _helper = null;
        _ready = false;
        if (helper == null) return;
        helper.Message -= OnHelperMessage;
        helper.Closed -= OnHelperClosed;
        try { helper.Send(new { cmd = "quit" }); } catch { }
        await helper.DisposeAsync().ConfigureAwait(false);
        OnHelperClosed();
    }

    public async ValueTask DisposeAsync()
    {
        try { await CloseHelperAsync().ConfigureAwait(false); }
        catch { /* ignore */ }
        await Task.CompletedTask;
    }

    // =====================================================================================
    // Helper process plumbing: a Unix domain socket + the ble-helper.app bundle.
    // =====================================================================================

    private sealed class HelperConnection : IAsyncDisposable
    {
        private readonly Socket _socket;
        private readonly StreamWriter _out;
        private readonly Task _readLoop;
        private volatile bool _closed;
        private int _disposed;

        public event Action<JsonElement>? Message;
        public event Action? Closed;

        private HelperConnection(Socket socket)
        {
            _socket = socket;
            _out = new StreamWriter(new NetworkStream(socket, ownsSocket: false), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            _readLoop = Task.Run(ReadLoop);
        }

        /// <summary>Listen on a private Unix socket, launch ble-helper.app (through LaunchServices, so macOS
        /// attributes Bluetooth permission to the helper's own Info.plist), and wait for it to connect back.</summary>
        public static async Task<HelperConnection> StartAsync(TimeSpan acceptTimeout, CancellationToken ct = default)
        {
            string helper = FindHelper();
            // Keep the socket path short: sockaddr_un.sun_path is 104 bytes on macOS.
            string sockPath = $"/tmp/om-ble-{Environment.ProcessId}-{Random.Shared.Next(0x100000, 0xFFFFFF):X}.sock";
            try { File.Delete(sockPath); } catch { }
            var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            Socket accepted;
            try
            {
                listener.Bind(new UnixDomainSocketEndPoint(sockPath));
                // Owner-only: the socket carries board data and commands, so other local users must not be able to
                // connect first. Set before Launch, so the window where a stranger could race the helper is closed.
                try { File.SetUnixFileMode(sockPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
                listener.Listen(1);
                Launch(helper, sockPath);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(acceptTimeout);
                accepted = await listener.AcceptAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("the Bluetooth helper didn't start (macOS may have blocked it)");
            }
            finally
            {
                try { listener.Close(); } catch { }
                try { File.Delete(sockPath); } catch { }
            }
            return new HelperConnection(accepted);
        }

        private static void Launch(string helper, string sockPath)
        {
            ProcessStartInfo psi;
            if (Directory.Exists(helper) && helper.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            {
                // An .app bundle: open(1) goes through LaunchServices, giving the helper its own TCC identity.
                psi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
                psi.ArgumentList.Add("-n");        // new instance
                psi.ArgumentList.Add("-g");        // don't bring to the foreground
                psi.ArgumentList.Add(helper);
                psi.ArgumentList.Add("--args");
                psi.ArgumentList.Add(sockPath);
            }
            else
            {
                // A plain executable (OPENMIX_BLE_HELPER override for development).
                psi = new ProcessStartInfo(helper) { UseShellExecute = false };
                psi.ArgumentList.Add(sockPath);
            }
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("couldn't launch ble-helper");
        }

        private static string FindHelper()
        {
            var env = Environment.GetEnvironmentVariable("OPENMIX_BLE_HELPER");
            if (!string.IsNullOrEmpty(env) && (Directory.Exists(env) || File.Exists(env))) return env;
            foreach (var cand in new[] { Path.Combine(AppContext.BaseDirectory, "ble-helper.app"), Path.Combine(AppContext.BaseDirectory, "tools", "ble-helper.app") })
                if (Directory.Exists(cand)) return cand;
            throw new FileNotFoundException("ble-helper.app wasn't found next to OpenMix (build it with Mac/ble-helper.swift)");
        }

        public void Send(object payload)
        {
            if (_closed) throw new IOException("Bluetooth helper connection is closed");
            string json = JsonSerializer.Serialize(payload);
            lock (_out)
            {
                _out.Write(json);
                _out.Write('\n');
                _out.Flush();
            }
        }

        private async Task ReadLoop()
        {
            try
            {
                using var reader = new StreamReader(new NetworkStream(_socket, ownsSocket: false), new UTF8Encoding(false));
                while (true)
                {
                    string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null) break;
                    if (line.Length == 0) continue;
                    JsonElement root;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        root = doc.RootElement.Clone();
                    }
                    catch { continue; }
                    try { Message?.Invoke(root); } catch { }
                }
            }
            catch { /* socket closed */ }
            finally
            {
                _closed = true;
                try { Closed?.Invoke(); } catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _closed = true;
            try { _socket.Shutdown(SocketShutdown.Both); } catch { }
            try { _socket.Close(); } catch { }
            try { await Task.WhenAny(_readLoop, Task.Delay(500)).ConfigureAwait(false); } catch { }
            try { _out.Dispose(); } catch { }
        }
    }
}
