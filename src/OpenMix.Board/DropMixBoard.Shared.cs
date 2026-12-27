namespace OpenMix.Board;

/// <summary>Logical board characteristics (see <see cref="BoardUuids"/>). The transports map these to GATT
/// characteristics (WinRT objects on Windows, helper names on macOS).</summary>
public enum BoardCharacteristic { ReqOp, OpSts, BtnSts, ImdLed, LedBrtSeq, LedTime, Battery }

/// <summary>The board API, shared by both platforms. The partial class in DropMixBoard.cs (Windows, WinRT GATT) or
/// DropMixBoard.Mac.cs (macOS, CoreBluetooth helper) supplies the transport: ConnectAsync, WriteAsync, ReadAsync,
/// HasCharacteristic and DisposeAsync. Everything the reverse-engineered protocol needs — request/response framing,
/// slot tracking, card add/remove events, LED encodings, battery and signature reads — lives here once.</summary>
public sealed partial class DropMixBoard : IAsyncDisposable
{
    private volatile bool _ready;
    private readonly SemaphoreSlim _reqLock = new(1, 1);
    private readonly BoardProtocol.FrameReassembler _reassembler = new();
    private readonly SlotTracker _tracker = new();
    private TaskCompletionSource<BoardProtocol.Frame>? _pending;

    public event Action<CardEvent>? CardChanged;

    /// <summary>While true, slot polling pauses (the app suppresses card-count requests during the wheel,
    /// coin flip and Clash start) and resumes reading afterwards.</summary>
    public Func<bool>? SuspendPolling { get; set; }

    /// <summary>What the tracker believes is on each game slot (bottom → top).</summary>
    public IReadOnlyList<Cti>[] Contents() => Enumerable.Range(0, 5).Select(i => _tracker.Contents((Slot)i)).ToArray();
    public int CardCount => Contents().Sum(c => c.Count);

    /// <summary>Seed the tracker with known stacks (after a reconnect).</summary>
    public void Seed(IReadOnlyList<Cti>[] stacks) { for (int i = 0; i < 5 && i < stacks.Length; i++) _tracker.Seed((Slot)i, stacks[i]); }

    /// <summary>BluetoothBoardReader kAutomatic read size: Tiny if &lt;10 cards and no stack ≥4; Small if a stack has
    /// 4–6 or there are 10–24 cards; Medium if &lt;45 cards and no stack ≥10; else Large.</summary>
    public static BoardProtocol.ReadSize AutoReadSize(int total, int tallest) =>
        total < 10 && tallest < 4 ? BoardProtocol.ReadSize.Tiny
        : tallest <= 6 && total < 25 ? BoardProtocol.ReadSize.Small
        : total < 45 && tallest < 10 ? BoardProtocol.ReadSize.Medium
        : BoardProtocol.ReadSize.Large;
    public event Action<SlotContents>? SlotResynced;
    public event Action<BoardButton>? ButtonPressed;
    public event Action<int>? BatteryLevelChanged;      // percent
    public event Action<string>? Log;
    /// <summary>Raw traffic trace (hex), for tuning against hardware. Null = off.</summary>
    public Action<string>? Trace { get; set; }
    /// <summary>Raised when the BLE link drops after a successful connect.</summary>
    public event Action? Disconnected;
    public string? DeviceName { get; private set; }
    public string? FirmwareVersion { get; private set; }
    public bool IsConnected => _ready;

    /// <summary>GetBluetoothRSSIConnectThreshold: adverts weaker than this (dBm) don't connect (-60); the connect
    /// panel's retry sets IgnoreRssi (the original's threshold -999).</summary>
    public int RssiThreshold { get; set; } = -60;
    public bool IgnoreRssi { get; set; }
    /// <summary>A board was heard but too far away (BluetoothConnectionChecker OutOfRange).</summary>
    public event Action<short>? OutOfRange;
    /// <summary>BluetoothBoardReader: not board-ready within 8 s of connecting → disconnect, connection failed.</summary>
    public static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(8);
    /// <summary>The last attempt found a board but couldn't get it ready (the panel's "ERROR CONNECTING").</summary>
    public bool ConnectFailed { get; private set; }

    // ---- transport contract (implemented by DropMixBoard.cs / DropMixBoard.Mac.cs) --------------------------
    //   public Task<bool> ConnectAsync(TimeSpan timeout, bool includeOta = false)
    //   Task WriteAsync(BoardCharacteristic which, byte[] data)      throws IOException if the link/characteristic is gone
    //   Task<byte[]?> ReadAsync(BoardCharacteristic which)           null on failure
    //   bool HasCharacteristic(BoardCharacteristic which)
    //   public ValueTask DisposeAsync()
    // Transports call the helpers below when the link comes up or drops, and forward raw indications to OnDataTx,
    // OnOpSts and OnButton.

    /// <summary>A transport calls this once the link is ready: remembers the device details and logs it.</summary>
    private void MarkConnected(string? name, string? firmware)
    {
        DeviceName = name;
        FirmwareVersion = firmware;
        _ready = true;
        Log?.Invoke($"connected to {name} (fw {firmware ?? "?"})");
    }

    /// <summary>A transport calls this when the link drops: raises Disconnected once per successful connect.</summary>
    private void MarkDisconnected()
    {
        if (!_ready) return;
        _ready = false;
        Disconnected?.Invoke();
    }

    private void OnDataTx(byte[] raw)
    {
        Trace?.Invoke($"rx DATA_TX {Hex(raw)}");
        BoardProtocol.Frame? frame = _reassembler.Feed(raw);
        if (_reassembler.NeedsContinue)
        {
            // pull the next fragment
            WriteAsync(BoardCharacteristic.OpSts, BoardProtocol.ContinueCommand.ToArray())
                .ContinueWith(t => Log?.Invoke($"continue failed: {t.Exception?.InnerException?.Message}"), TaskContinuationOptions.OnlyOnFaulted);
            return;
        }
        if (frame is { } f) _pending?.TrySetResult(f);
    }

    private void OnOpSts(byte[] raw) => Trace?.Invoke($"rx OP_STS {Hex(raw)}");

    private void OnButton(byte[] b)
    {
        Trace?.Invoke($"rx BTN_STS {Hex(b)}");
        if (b.Length > 0 && Enum.IsDefined(typeof(BoardButton), (int)b[0]))
            ButtonPressed?.Invoke((BoardButton)b[0]);
    }

    private static string Hex(byte[] b) => Convert.ToHexString(b);

    /// <summary>Send a request on REQ_OP and await the matching reassembled response.</summary>
    private async Task<BoardProtocol.Frame> RequestAsync(byte[] request, TimeSpan? timeout = null)
    {
        await _reqLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _pending = new TaskCompletionSource<BoardProtocol.Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
            await WriteAsync(BoardCharacteristic.ReqOp, request).ConfigureAwait(false);
            var done = await Task.WhenAny(_pending.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(2)))
                                 .ConfigureAwait(false);
            if (done != _pending.Task) throw new TimeoutException($"no response to op 0x{request[0]:X2}");
            return _pending.Task.Result;
        }
        finally { _pending = null; _reqLock.Release(); }
    }

    // ---- high-level operations -------------------------------------------------

    /// <summary>Poll all slots once; emit card add/remove events, resolving ambiguous
    /// changes with an A5 full read.</summary>
    public async Task PollAsync()
    {
        var (total, tallest) = _tracker.Heights();
        var poll = await RequestAsync(BoardProtocol.BuildPoll(0x1F, AutoReadSize(total, tallest)));
        if (poll.Opcode != BoardProtocol.OpPoll) return;
        var summaries = BoardProtocol.ParsePoll(poll.Payload);

        var events = _tracker.Update(summaries, out var needFull);
        foreach (var ev in events) CardChanged?.Invoke(ev);

        foreach (var slot in needFull)
        {
            var read = await RequestAsync(BoardProtocol.BuildReadCtis(BoardProtocol.SlotMaskBit(slot)));
            if (read.Opcode != BoardProtocol.OpReadCtis) continue;
            var ctis = BoardProtocol.ParseCtis(read.Payload);
            foreach (var ev in _tracker.ApplyFullRead(slot, ctis)) CardChanged?.Invoke(ev);
            SlotResynced?.Invoke(new SlotContents(slot, ctis));
        }
    }

    /// <summary>Continuously poll until the token is cancelled.</summary>
    public async Task RunPollLoopAsync(TimeSpan interval, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { if (SuspendPolling?.Invoke() != true) await PollAsync(); }
            catch (Exception ex) { Log?.Invoke($"poll error: {ex.Message}"); }
            try { await Task.Delay(interval, token); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Read the 64-bit UIDs of the cards in a slot (A4).</summary>
    public async Task<ulong[]> ReadUidsAsync(Slot slot)
    {
        var f = await RequestAsync(BoardProtocol.BuildReadUids(BoardProtocol.SlotMaskBit(slot)));
        return f.Opcode == BoardProtocol.OpReadUids ? BoardProtocol.ParseUids(f.Payload) : Array.Empty<ulong>();
    }

    /// <summary>Request the ECDSA signature bytes for a card UID (A6). A 3-byte payload
    /// means the board reported failure (returns empty).</summary>
    public async Task<byte[]> ReadSignatureAsync(ulong uid, TimeSpan? timeout = null)
    {
        var f = await RequestAsync(BoardProtocol.BuildSignatureRequest(uid), timeout ?? TimeSpan.FromSeconds(4));
        return f.Payload.Length <= 3 ? Array.Empty<byte>() : f.Payload;
    }

    public Task SetLedsAsync(IReadOnlyList<LedColor> leds10) =>
        WriteAsync(BoardCharacteristic.ImdLed, BoardProtocol.EncodeImmediateLeds(leds10));

    /// <summary>IMD_LED with 20 pre-encoded bytes (see <see cref="BoardLeds"/>).</summary>
    public Task SetLedsRawAsync(byte[] bytes20) =>
        HasCharacteristic(BoardCharacteristic.ImdLed) ? WriteAsync(BoardCharacteristic.ImdLed, bytes20) : Task.CompletedTask;

    /// <summary>LED_BRT_SEQ with 20 pre-encoded bytes (5 slots × 8 nibbles).</summary>
    public Task SetBrightnessRawAsync(byte[] bytes20) =>
        HasCharacteristic(BoardCharacteristic.LedBrtSeq) ? WriteAsync(BoardCharacteristic.LedBrtSeq, bytes20) : Task.CompletedTask;

    public Task SetBrightnessSequenceAsync(float[][] perSlot8) =>
        WriteAsync(BoardCharacteristic.LedBrtSeq, BoardProtocol.EncodeBrightnessSeq(perSlot8));

    public Task SetLedStepTimeAsync(byte value = 0x14) =>
        HasCharacteristic(BoardCharacteristic.LedTime) ? WriteAsync(BoardCharacteristic.LedTime, BoardProtocol.LedTime(value)) : Task.CompletedTask;

    public async Task<int> ReadBatteryPercentAsync()
    {
        var b = await ReadAsync(BoardCharacteristic.Battery).ConfigureAwait(false);
        if (b is not { Length: > 0 }) return -1;
        int pct = b[0];
        BatteryLevelChanged?.Invoke(pct);
        return pct;
    }
}
