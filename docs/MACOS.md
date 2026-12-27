# OpenMix on macOS

OpenMix now builds and runs on macOS (12 Monterey or later, Apple Silicon or Intel). Windows keeps its original
WinRT/NAudio/Inno Setup build; on macOS the parts that were Windows-only have native replacements, and the rest of the
code (game rules, mix engine, card database, importer, phone web app) is shared unchanged.

| Piece | Windows | macOS |
| --- | --- | --- |
| Board link (Bluetooth LE) | WinRT GATT transport (`DropMixBoard.cs`) | CoreBluetooth helper transport (`DropMixBoard.Mac.cs` + `Mac/ble-helper.swift`) |
| Audio output | NAudio `WaveOutEvent` (`Playback.cs`) | CoreAudio default-output AudioUnit (`Playback.Mac.cs` + `CoreAudioOut.cs`) |
| Window | Photino + WebView2 on an STA thread | Photino + WKWebView on the main thread |
| Importer images | `System.Drawing` | SkiaSharp (same code on both platforms) |
| Import tools | `AssetStudioModCLI.exe`, `Il2CppDumper.exe` | the portable `AssetStudioModCLI.dll` and `Il2CppDumper.dll` run on a private .NET 9 runtime |
| Copy from phone (adb) | Android platform-tools zip for Windows | Android platform-tools zip for macOS (`platform-tools_r35.0.0-darwin.zip`) |
| App packaging | Inno Setup installer | `OpenMix.app` built by `installer/mac/build.sh` |

Everything else — `OpenMix.Cards`, `OpenMix.Game`, the mix engine in `OpenMix.Audio` (MIDI, sampler, NVorbis, DSP), the
importer's data parsing, the ASP.NET host and the phone web app — is plain .NET and shared by both builds.

## Running from source (development)

Requirements: the .NET 9 SDK (`https://dot.net`) and the Xcode command line tools (`xcode-select --install`, for
`swiftc` and `codesign`).

```sh
dotnet build OpenMix.sln -c Release
dotnet run -c Release --project src/OpenMix.Board.TestConsole -- --selftest

# first run opens the setup window; import your DropMix 1.9.0 APK + OBB there, or headless:
dotnet run -c Release --project src/OpenMix.Host -- --no-window --port 5080
```

The command line options are the same as on Windows (`--board`, `--no-board`, `--board-trace`, `--no-audio`,
`--no-window`, `--port`, `--content`, `--import ...`). `OPENMIX_ADB=adb` picks a specific adb binary, and
`OPENMIX_ADB_ZIP=<zip>` lets setup install adb from a local copy of Google's platform-tools zip.

Where things live on macOS:

- Imported game content, settings, collection and logs: `~/Library/Application Support/OpenMix/content`
  (override with `--content <dir>` or `OPENMIX_CONTENT=<dir>`).
- First-run APK/OBB uploads: `~/Library/Application Support/OpenMix/import`.
- adb installed by setup: `~/Library/Application Support/OpenMix/platform-tools`.
- Mix exports: `~/Documents/OpenMix Exports` (same as other platforms).

### Permissions

- **Bluetooth**: the board driver is a small helper app, `ble-helper.app`, bundled next to OpenMix. macOS asks
  *"OpenMix Bluetooth Helper would like to use Bluetooth"* the first time it scans (once per signature; ad-hoc
  rebuilds count as a new app). The helper is launched through LaunchServices so this prompt appears even when
  OpenMix itself was started from a terminal.
- **Local network**: the first time a phone or the setup page connects, macOS may ask to allow incoming connections
  (and, on macOS 15+, for local-network access). Allow it, or phones won't reach the table. If the firewall is on and
  blocks it, add OpenMix under System Settings → Network → Firewall → Options.
- No administrator rights, kernel extensions or drivers are needed.

## Building OpenMix.app

```sh
bash installer/mac/build.sh                 # this Mac's architecture (arm64 or x64)
bash installer/mac/build.sh --arch x64      # cross-build for Intel
bash installer/mac/build.sh --with-adb      # also bundle Android platform-tools (adb) in the app
```

The script:

1. Downloads the pinned import tools into `build/mac/tools` (hashes verified) unless `--tools-dir` supplies them:
   - AssetStudioModCLI 0.20.0, portable net9 build (`AssetStudioModCLI_net9_portable.zip`)
   - Il2CppDumper 6.7.46, net7 framework-dependent build (`Il2CppDumper-net7-v6.7.46.zip`)
   - a private .NET 9.0.23 runtime (`tools/dotnet`, installed with Microsoft's `dotnet-install.sh`)
2. Publishes `OpenMix.Host` self-contained for `osx-arm64` or `osx-x64` (`--arch x64` on an Apple Silicon Mac also
   compiles the Bluetooth helper with an `x86_64` Swift target).
3. Assembles `build/mac/OpenMix.app`:
   - `Contents/MacOS/` — the self-contained host, `wwwroot/`, `ble-helper.app`
   - `Contents/Resources/` — `AppIcon.icns` (converted from `app.ico`), `tools/` (AssetStudio, Il2CppDumper,
     private .NET runtime, optional adb), `LICENSE`, `THIRD_PARTY.md`, `licenses/`
   - `Contents/Info.plist` — bundle id `io.github.allencook.openmix`, usage descriptions for Bluetooth and local
     network, `NSAllowsLocalNetworking` for the `http://localhost` table page
4. Signs the app ad-hoc (or with `--sign "Developer ID Application: ..."`) and verifies it with `codesign`.
5. Zips it to `build/mac/OpenMix-0.1.0-macOS-<arch>.zip`.

Tools live in `Contents/Resources/tools` because `codesign` requires `Contents/MacOS` to hold only signed code
(and its `--deep` mode trips over the .NET runtime's `Microsoft.NETCore.App` folder, which looks like a bundle). The
app finds them through `ToolPaths` (`src/OpenMix.Importer/ToolPaths.cs`), which checks `tools/` next to the binary and
`../Resources/tools`.

### Signing and notarization

The default ad-hoc signature is enough to run OpenMix on the Mac that built it (Terminal/Gatekeeper will still warn
for copies downloaded from the internet). To distribute a build outside your Mac you need an Apple Developer ID:

```sh
bash installer/mac/build.sh --sign "Developer ID Application: Your Name (TEAMID)"
xcrun notarytool submit build/mac/OpenMix-0.1.0-macOS-arm64.zip --keychain-profile <profile> --wait
xcrun stapler staple build/mac/OpenMix.app
```

`--sign` switches on the hardened runtime and signs the nested .NET hosts with the JIT entitlements in
`installer/mac/entitlements.plist`. This path has not been exercised in this fork (it needs a Developer ID
certificate); the ad-hoc build is tested.

The bundle identifier is `io.github.allencook.openmix` (helper: `io.github.allencook.openmix.ble-helper`). Change both
in `installer/mac/Info.plist` and `src/OpenMix.Board/Mac/ble-helper-Info.plist` if you fork under another name.
Because macOS keys Bluetooth/local-network permissions to the bundle id and signature, changing either makes macOS
ask again.

## How the macOS pieces work

### Board link: `ble-helper.app`

`DropMixBoard` is one partial class split into a platform-neutral protocol layer and two transports:

- `DropMixBoard.Shared.cs` — everything above the link, written once for both platforms: the public events and
  properties, slot tracking, request/response framing (`RequestAsync`), polling (`PollAsync`, `RunPollLoopAsync`),
  card UID and signature reads, LED writes, battery reads, and the `BoardCharacteristic` enum the transports map to
  their GATT handles. The pure helpers (`BoardProtocol`, `SlotTracker`, `BoardLeds`, `CardSignature`) are untouched.
- `DropMixBoard.cs` (Windows) — WinRT GATT: scan by service UUID/name, pair, discover services and characteristics,
  subscribe, and map `BoardCharacteristic` to `GattCharacteristic`.
- `DropMixBoard.Mac.cs` (macOS) — the same `BoardCharacteristic` contract over `ble-helper.app`. It listens on a
  private Unix domain socket (`/tmp/om-ble-<pid>-<rand>.sock`) and launches the helper with
  `open -n -g ble-helper.app --args <socket>`. Commands and events are newline-delimited JSON: `scan`, `connect`,
  `write`, `read`, `disconnect`, `quit` in; `found`, `scan_out_of_range`, `connected`, `notify`, `disconnected`,
  `write_done`, `read_done`, `log` out. The C# side owns the scan and 8-second ready timeouts and reconnect logic.
- The helper (`src/OpenMix.Board/Mac/ble-helper.swift`) is a ~470-line Swift program using CoreBluetooth, compiled
  during `dotnet build` by the `BuildBleHelper` target in `OpenMix.Board.csproj` and copied to the output as
  `ble-helper.app` with `Mac/ble-helper-Info.plist`. It scans with `CBCentralManager` (matching the board's card
  service UUID or the `DropMix` name prefix, reporting weak boards as out-of-range), connects, discovers the card,
  device-info and battery services, subscribes to `DATA_TX`/`OP_STS`/`BTN_STS`, reads the firmware string, then
  reports `connected`. Writes are queued per characteristic; `withResponse` writes await CoreBluetooth's completion,
  `withoutResponse` writes complete when handed to the stack. Pairing is automatic: CoreBluetooth bonds the first
  time an encrypted characteristic is accessed (the board uses Just Works / ConfirmOnly), so there is no macOS
  equivalent of `EnsurePairedAsync`, and no equivalent of `RequestPreferredConnectionParameters` is needed.
- `TestConsole --scan` (list every BLE advertiser) stays Windows-only; on macOS the helper scans only for DropMix
  boards, as the Windows board driver does.

### Audio: CoreAudio output

`Playback.Mac.cs` replaces NAudio's `WaveOutEvent` with `CoreAudioOut.cs`, a small P/Invoke wrapper around
AudioToolbox's default-output AudioUnit (`kAudioUnitSubType_DefaultOutput`). The unit is configured for interleaved
float32 stereo at `MixEngine.SampleRate` (24 kHz) and its render callback calls `MixEngine.Read` — the same method
NAudio calls on Windows. The `DM_MUTE=1` test switch still renders silently.

The mix engine's `OutputLatency` stays at 0.15 s (the WaveOut latency the Windows lights were tuned against). CoreAudio's
buffer is shorter, so the board lights may lead the music slightly on a real board; use `POST /api/board/lights
{"offset": <seconds>}` (or the light calibration in Settings) to adjust, exactly as on Windows.

### Window

Photino.NET is cross-platform (WKWebView on macOS), but its window loop must run on the process main thread there.
`Program.cs` and `SetupMode.cs` start Kestrel with blocking waits so control never leaves the main thread, and
`RunTableWindow` runs the window directly on macOS (Windows still uses its own STA thread).

Photino's macOS app delegate terminates the application when its last window closes, so the setup → game hand-off
can't happen after `window(...)` returns as it does on Windows. When **Start OpenMix** is clicked, the setup instance
deletes the uploaded archives, launches its replacement through LaunchServices
(`open -n -a OpenMix.app --args --wait-pid <pid> ...`, keeping the app-bundle identity) and then stops;
`--wait-pid` makes the replacement wait for the setup process to exit so it can bind port 5080, after which it starts
the game normally. In normal play, closing the table window ends the process the same way.

### Importer

- Image work that used `System.Drawing` (cropping FX pictograms, tinting the wheel pointer, cutting the spinner's
  cancel button, card thumbnails, reading font atlas alpha) now uses SkiaSharp, which works on both platforms.
- `AssetExport.RunTool` runs `.dll` tools through the dotnet muxer and sets `DOTNET_ROLL_FORWARD=LatestMajor` so
  Il2CppDumper's net7 build runs on the bundled net9 runtime; `AssetStudioModCLI` uses the portable net9 build.
- Tools run from a writable temp folder (`$TMPDIR/OpenMix-tool-work`): AssetStudioModCLI creates its `temp` cache
  folder in the current directory, and for an app launched from Finder that directory is `/` (read-only).
- Il2CppDumper must not wait for a key press: the stock `config.json` has `"RequireAnyKey": true`, which throws
  `Console.ReadKey` when there is no console (after the dump has already succeeded). `installer/mac/build.sh` writes a
  non-interactive `config.json`, as `installer/build.ps1` does on Windows; if a user-supplied tool folder still has
  the stock config (`--il2cppdumper` / `OPENMIX_IL2CPPDUMPER`), `SceneDump` copies it to the work directory and
  patches the copy.
- The Arial fallback font comes from `/System/Library/Fonts/Supplemental/arial.ttf` on macOS.
- Hard links use libc's `link(2)` (Windows keeps `CreateHardLink`).

### Setup: adb

`SetupMode` downloads `platform-tools_r35.0.0-darwin.zip` (SHA-256 pinned) when the user clicks "Install adb", extracts
`adb`, `NOTICE.txt` and `source.properties`, marks `adb` executable and checks `adb version`. Bundling adb in the app
is optional (`--with-adb`); if `adb` is already on `PATH` it is used as-is.

## Status

Verified on an Apple Silicon Mac (macOS 26) with a physical DropMix board (firmware `C3410_CSR_GTR_PR03`), cards, and a
DropMix 1.9.0 APK + `main.21.obb`:

- Solution builds for macOS (`net9.0`) and still cross-compiles for the Windows TFMs (`-p:OS=Windows_NT
  -p:EnableWindowsTargeting=true`); `OpenMix.Board.TestConsole --selftest` passes 34/34.
- Board on real hardware through `ble-helper.app`: scan/find, connect (CoreBluetooth bonded automatically, no pairing
  dialog), firmware `C3410_CSR_GTR_PR03` and battery reads, EQ button indication (`BTN_STS 01`), 437/437 `A3` polls
  answered, single card add/lift, two-card stack events, multi-card delta → `A5` full resync
  (`81 05 A5 22 53 5E AD` → `resynced [8787, 24237]`), and LED writes (`led_time`, `imd_led`) accepted.
- Full setup import from the app running with `/` as its working directory: images/text (2409 assets, 1504 files
  placed, FX pictograms cropped, pointer tinted), fonts (3 TTFs rebuilt), sounds (1101 FMOD sounds + 246 instruments),
  MixGrid levels, scene settings (6658 objects dumped; walkthrough, guide, lanes, party, coin curve, FMOD mix and game
  tables imported). Content: 316 MB under `~/Library/Application Support/OpenMix/content`.
- Setup → game hand-off: clicking Start OpenMix removes the uploaded archives, exits the setup process, and the
  replacement launched with `--wait-pid` comes up in game mode — `cards: 440`, `audio: playing on default output`,
  table server on `:5080`, window open, board auto-connected (`boardStatus.state: connected`, battery 100).
- CoreAudio output renders real-time frames from `MixEngine.Read`; Photino window on the main thread; bundled tools
  found in `Contents/Resources/tools`; adb install from the pinned zip; SkiaSharp image helpers; `OpenMix.app` builds,
  signs ad-hoc and passes `codesign --verify --deep --strict`.
- Freestyle with the real board: placing a card updates the pads (card art shows) and starts the mix (e.g. `Bring Me To
  Life` set 95 BPM/E minor; the DropMix button transitioned to 128 BPM/C major). The card's music loop itself is
  silent with only the game's files: its patches name 1,442 encrypted `.mogg` stems across the 117 downloaded cards
  and none has a plain `.ogg`/`.wav` beside it (by design — see `docs/GETTING_STARTED.md`); OpenMix now logs that
  when a loop renders silent. OBB sounds (transitions, voice lines, UI sounds) are readable.

UI fixes made after the first play session: the Collection screen's left column no longer clips its hint/links (its
counters were compacted) and it shows `MISSING <n>` in the top bar and a `MISSING CARDS (n)` link (the new Missing
cards screen); the top-bar `?`/gear icons work on every menu screen; badge unlock pop-ups no longer flash (they have
their own layer, and the board/score layers are no longer re-inserted on every 400 ms redraw); `/art` 404s are no
longer sent with a long cache lifetime, so art downloaded later always appears.

Not yet verified:

- Interactive play in the app: adding cards to the collection (board signature check and UI), downloading card
  content from the card server, phone controllers joining over Wi-Fi, Clash/Party/Lanes/MixGrid flows, and
  board-light scenes against CoreAudio's output latency (use `POST /api/board/lights {"offset": s}` to tune).
- Board link-loss/reconnect under the host (the helper reports disconnects; the host's reconnect loop is the shared
  Windows code) — not yet observed on macOS hardware.
- Developer ID signing and notarization (no Apple Developer certificate was available here).

If the board misbehaves on macOS, run with `--board-trace` (or the test console's `--trace`) and compare the
`tx`/`rx` lines with `docs/BOARD.md`; the helper forwards every raw indication byte-for-byte.

## Linux?

Not supported by this fork. The non-Windows build uses the macOS CoreBluetooth helper and CoreAudio; on Linux it
compiles but the board driver and audio output won't start.
