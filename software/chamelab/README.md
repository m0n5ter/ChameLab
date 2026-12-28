# ChameLab - Avalonia GUI for Chameleon Ultra

A cross-platform desktop + mobile client for the Chameleon Ultra, built with
**Avalonia 12.2**, **ReactiveUI** (ReactiveUI.Avalonia 12.1.9) and the
**Actipro Modern Theme** (26.2). It replaces the older GUI with a single
responsive UI that adapts from a docked side-navigation on desktop to an overlay
drawer on phones.

## Projects

| Project | Target | Notes |
| --- | --- | --- |
| `ChameLab.Core` | `net10.0` | No UI: protocol, TCP/relay transports, crypto and key recovery, libraries, sync |
| `ChameLab` | `net10.0` | Shared UI: view models, views, theme |
| `ChameLab.Serial` | `net10.0` | USB serial transport and firmware updates (Desktop, CLI, Tools) |
| `ChameLab.Sqlite` | `net10.0` | Native SQLite for the card and dictionary libraries (Desktop, Android, iOS, CLI) |
| `ChameLab.Desktop` | `net10.0` | Windows/macOS/Linux. Serial (USB-CDC) + TCP transports |
| `ChameLab.Android` | `net10.0-android` | Phone/tablet. USB CDC (OTG) + BLE (Nordic UART) + TCP transports |
| `ChameLab.iOS` | `net11.0-ios` | Phone/tablet (build on macOS). BLE + TCP |
| `ChameLab.Browser` | `net10.0-browser` | WebAssembly build. Web Serial + Web Bluetooth + TCP |

Package versions are centralized in [`Directory.Packages.props`](Directory.Packages.props).

## Desktop release packages

`build_gui.yml` publishes the app. On macOS and Linux it builds native backend packages using
`ChameLab.Tools package-desktop RID VERSION PUBLISH_DIR OUTPUT_DIR`, then publishes
again with `-p:DesktopSetupPackages=<absolute native package directory>`. These resources
contain only the first publish, so there is no recursive embedding. On Windows the single
published NativeAOT executable installs and uninstalls itself directly in C# without an
embedded Inno Setup payload.
`package-universal RID VERSION PUBLISH_DIR OUTPUT_DIR` creates the public Windows EXE,
macOS DMG and Linux RUN. Windows has one download for portable use and installation.
PKG/DEB/RPM remain available for direct package-manager installs and automatic updates.
Release publication inserts the version into all public asset names.

- Windows x64: pure-C# self-installer (`WindowsInstaller`), per-user installation in
  `%LOCALAPPDATA%\Programs\ChameLab` (or a chosen folder), optional desktop shortcut,
  Start Menu shortcuts, and stable `HKCU\...\Uninstall` registration.
- macOS arm64/x64: `sips`, `iconutil`, `codesign`, `pkgbuild` and `productbuild` from
  Xcode tools; a PKG installs an ad-hoc-signed app bundle to `/Applications/ChameLab.app`
  and atomically replaces the previous bundle. The installer requires macOS 15 or newer.
- Linux x64: `binutils`, `dpkg-deb` and `rpmbuild` (`rpm` package on Ubuntu); DEB/RPM
  install to `/opt/chamelab` with a desktop entry, icon and udev rules. Versions use
  `+dev.N` so a dev build sorts after its base release, matching the app's update checker.

The common Avalonia wizard (`SetupApplication`, `SetupWindow`, `DesktopSetup`) keeps one
fixed-size window for Welcome → Installing → Ready, reuses the clickable animated logo,
and shows the app/firmware versions. It uses the installed copy's language, or the system
language when there is no installation. Theme/accent preferences use system theme fallback.
The portable Ready page is recorded separately for each app version. All persistent setup
flags are in the user data directory’s `installation.json`, with automatic migration of older
flags. Installation detection uses Windows registration, the macOS bundle, or the Linux package
database; no per-install marker is needed. Installed copies download the
exact platform/version asset from `version.json`, require its GitHub SHA-256 digest, and
check its length/hash before execution. A helper acknowledges startup before the old
app exits and waits for the old process before invoking the native package manager.
A private copy of the running NativeAOT executable owns the entire wizard, including the
download; the old app closes only after a verified package is ready. On Windows the downloaded
universal EXE runs its pure-C# silent installer directly (and keeps `--extract-setup-package`
for compatibility with older installed versions updating to a newer release). Native package
transactions are never killed midway.

Stable and dev builds update the same installation. The custom uninstall wizard uses the same
theme, language and animated background. It asks whether to keep personal data (the default)
or delete cards, dictionaries, settings and sync data. App files, shortcuts, autostart entries,
registration and caches are removed in both cases. `--uninstall --silent` keeps personal data;
adding `--remove-data` explicitly opts into deleting it. A private temporary helper lets the
uninstaller delete the executable and native cache without leaving loaded-file locks.
CI verifies embedded payload hashes, Windows install/reinstall/uninstall, Linux desktop
integration, macOS bundle signatures, custom uninstall and developer metadata (`m0n5ter`). `--setup-preview` opens the wizard without
installing anything; its Install/Just run buttons preview page transitions. The VS profiles
also include `--setup-preview-installing`, `--setup-preview-complete` and `--setup-preview-uninstall` for individual
pages. `--run-portable` starts the app directly. Windows installs register normal and silent
uninstall commands under the current user's Installed apps entry. Signing with publisher
certificates and Apple notarization are not configured.

## Architecture

```
Transport  (ITransport / ITransportScanner)
  ├─ SerialTransport    (Desktop, System.IO.Ports, auto-detects VID 0x6868)
  ├─ BleTransport       (Android/iOS, Plugin.BLE over Nordic UART Service)
  ├─ WebSerialTransport (Browser, navigator.serial via JS interop)
  ├─ WebBluetoothTransport (Browser, navigator.bluetooth over Nordic UART Service)
  └─ TcpTransport       (Core, host:port - bridge / simulator)
        │
ChameleonConnection    frame codec (SOF/LRC) + async request/response loop
        │
ChameleonClient        typed command API (device info, slots, scan, MFC, settings)
        │
DeviceService          connection state + scanner registry (AppServices composition root)
        │
ViewModels (ReactiveUI) → Views (Actipro ModernTheme, adaptive SplitView shell)
```

The app and C# CLI share the protocol implementation in `ChameLab.Core`: a
big-endian frame `SOF | LRC1 | CMD | STATUS | LEN | LRC2 | DATA | LRC3`, with
responses matched to requests by command id.

## Features

- **Connect** - auto-scan serial ports (Chameleon VID flagged first) or a manual
  `host:port` network bridge.
- **Chameleon** - takes the place of Connect once a device is attached: model,
  firmware, git, chip id, BLE address, battery gauge, a Reader/Emulator mode
  toggle, firmware updates and the device settings (LEDs, sleep, buttons, BLE
  pairing, resets).
- **Slots** - all eight emulation slots as cards (HF/LF type + nickname), tap to
  activate, save to flash.
- **Read** - HF (ISO14443-A) and LF (EM410x) scans with decoded UID/ATQA/SAK/ATS.
  MIFARE Classic cards (Mini / 1K / 4K) can then be dumped with a key dictionary,
  edited as hex and loaded into the active slot to emulate them.
- **Saved cards** - local card library (create / edit / duplicate / delete,
  search, color tags). Save straight from **Read**, import
  ChameleonUltraGUI JSON, Proxmark3 JSON, Flipper `.nfc` / `.rfid`, MCT, `.bin` /
  `.eml`, export to JSON (same format as ChameleonUltraGUI) and MIFARE Classic
  memory to `.bin` / `.eml`. Load any card into one
  of the eight slots - MIFARE Classic (blocks), Ultralight / NTAG (pages, version,
  signature, counters), ISO14443-4 and LF (EM410x, HID Prox, ioProx, Viking,
  PAC, Jablotron, IDTECK). Stored under `LocalApplicationData/ChameLab`
  (`localStorage` in the browser build).
- **mfkey32** - available in the card editor's attack toolbar after loading a
  MIFARE Classic card into a slot. The progress panel guides capture from a reader,
  saves recovered keys under the card's full UID, and waits for the original
  card on Chameleon before automatically reading it. Stop keeps recovered keys and any
  blocks already read; completion shows a green Done button. The previous device
  mode, active slot and emulator settings are restored when the operation ends.
- **Tools** - Sniff HF (`HF14A_SNIFF`): the Chameleon answers a reader as the card in
  its active slot; both sides are listed and labelled, and MIFARE Classic keys are
  recovered from the reader's authentications (mfkey32 / mfkey64). Proxmark3
  `.trace` load / save. Sniff LF (`LF_SNIFF`): 32 ms of the 125 kHz antenna signal as a
  zoomable waveform, level summary, modulation and clock guess and a Manchester
  decode. Raw `.bin` load / save, so saved captures open without a device.
- **Settings** - LED animation, sleep timeout, button functions; apply / save /
  reset.

**Key dictionaries** hold keys of 4 to 16 bytes, and one dictionary can mix
lengths. The list filters by length (4, 6, 8, 12 or 16 bytes: dictionaries with
keys of that length) together with the name/key search. In the key editor each row is
as long as its key: typing after a key's last byte lengthens it, Backspace and Insert
delete and insert bytes, and pasting several lines adds a key per line. A key shorter
than 4 bytes can't be saved. Text import keeps every 4- to 16-byte line, and JSON
backups keep the keys as they are; `keyLength` holds the most common length for
ChameleonUltraGUI. MIFARE Classic recovery uses the 6-byte keys of every dictionary, T55XX
password recovery the 4-byte ones.

**T55XX password recovery** is available in Tools and when writing an LF card.
Choose dictionaries with 4-byte keys using the key selector. Each candidate is checked by writing a different test ID and reading
it back. Tools then restores and verifies the original ID; the card writer writes and
verifies the requested ID. Both show the matching key, progress and Cancel. An empty
new-key field uses `20206666`. Cancellation waits for an active probe to be verified
and the original ID restored before returning. Keep the tag on the reader until this
finishes. Recovery needs firmware with raw T55XX block writes and a readable LF format;
normal writing also supports blank, unprotected tags.

**Farpointe / Pyramid writing** preserves the complete 128-bit frame and writes it to
T5577 as four big-endian data words at FSK2a, RF/50. The configuration is written last,
and a Pyramid scan must return the exact frame before the app reports success. This
uses the existing raw T55xx block command; firmware with Pyramid reading and raw block
writing needs no update. Write a saved Pyramid card from Saved cards, or use
`lf pyramid write --raw <32 hex digits>` in the console / CLI. For a new 26-bit ID use
`lf pyramid write --fc <0..255> --cn <0..65535>`. The generic command also accepts
`lf clone --type pyramid --id <32 hex digits>`. Password handling and the Keep / Set
choice work as for the other readable T55xx formats.

**IDTECK reading** uses the RF/2 phase of the RF/32 PSK1 signal and confirms two
identical complete 64-bit frames. `lf idteck read`, LF search and the saved-card
writer preserve the full eight-byte ID, including the `4944544B` preamble.
This requires firmware v2.4.23-cl or newer.

**PAC reading** in firmware v2.4.23-cl power-cycles the tag before repeated reads,
captures three complete frame periods in a single EasyDMA transfer (avoiding sample
gaps when BLE delays streaming ADC interrupts), and applies a sample-wise median
across the three periods to reject nonrepeating interference. The decoder filters
sub-bit LC ringing, retains fractional bit time across 32 clock phases, and checks
parallel NRZ hysteresis widths on clipped and full-range ADC paths, verifying UART
parity and the checksum. LF auto detection gives PAC the same 500 ms acquisition
budget as a direct read. Full signed ADC snapshots of failed PAC reads can be
inspected through command 3902 (legacy 3033) with parameters `10` through `1B` (12 successive
2048-byte chunks, little endian).

## Build & run

From this directory, `dotnet build` builds Desktop, CLI, libraries, tools, the
relay, and the test projects. Build Android, iOS, and Browser individually, or
run `dotnet build -p:Platform=AllPlatforms` on a host with all three platform
toolchains configured.

```bash
# Desktop (primary target)
dotnet run --project ChameLab.Desktop -c Debug
```

```bash
# WebAssembly (needs the wasm-tools workload for native Skia linking)
dotnet workload install wasm-tools
dotnet run --project ChameLab.Browser -c Debug
```

For browser recovery performance, use a published Release build:

```bash
dotnet publish ChameLab.Browser -c Release
```

Release publishing enables managed WebAssembly AOT, including the recovery code
executed in Web Workers. This increases publish time and download size but avoids
interpreting the CPU-heavy Crypto1 loops. Debug builds keep the interpreter for
fast iteration. Pass `-p:RunAOTCompilation=false` to publish without AOT when
comparing performance or investigating build issues.

```bash
# Android (needs the matching Android SDK platform installed once)
dotnet build -t:InstallAndroidDependencies -f net10.0-android ChameLab.Android
dotnet build ChameLab.Android -c Debug
```

iOS builds on macOS with the `ios` workload.

### Android USB connection

On a phone or tablet with USB Host / OTG support, connect the Chameleon using a
USB data cable (and an OTG adapter if needed). Open Connect, select the
`Chameleon (USB …)` entry and allow Android's USB access request. Devices appear
automatically while the Connect page is open; Rescan also refreshes the list.
Charge-only cables cannot carry the connection. Phones without USB Host support
can still connect over BLE.

The Android USB transport supports normal device commands, scans and card dumps.
Firmware updates on Android currently use BLE; USB bootloader flashing is not
implemented in the Android build. iOS continues to use BLE and TCP.

## Automatic key recovery

**Auto** is available in the read and target-card recovery panels. Every known or newly
recovered key is first checked against all remaining sector A/B keys, using firmware
batches when available. A key that took minutes to find may open the rest of the card
without another dictionary search or attack. If **Known card keys** is selected, Auto
first authenticates the keys saved for the full UID at their saved sector/A/B positions,
then checks older entries without positions. Saved keys are hints until confirmed on
the current card. Readable trailer B keys, including all-zero keys, are reused too.

For keys still missing, Auto checks supported static encrypted backdoors before any
dictionary search or PRNG-dependent attack. Stable captures are required before SEN
calculation starts. The selected dictionaries are checked locally against
the nonce, ciphertext and parity before recovery: only matching candidates are sent to
the card. A bounded pool of candidate lists is scheduled by estimated checking cost,
pair-seed compatibility and potential key reuse. After the first successful candidate
batch, Auto propagates the keys and checks whether the PRNG now permits a faster
seeded method. Otherwise it continues checking the remaining SEN candidates, with
a visible checked/total count.
If no backdoor works, firmware **2.3.16-cl** also supports collection with a known
ordinary sector key (command 2900, legacy 2023), with the same stability checks. This is a fallback
after applicable Nested, Static nested or Hardnested; an existing seed does not start
a long ordinary-key SEN search before those methods.
If keys remain, Auto chooses Nested for weak PRNG, Static nested for static PRNG, or
Hardnested for hardened PRNG when the firmware and local solver support it. Without a
seed it tries Darkside where applicable, then searches the selected dictionaries only
until a seed is found. Failed attacks leave unresolved keys available for dictionary
fallback. Two failed Nested attempts clear its calibration and allow a Hardnested
fallback before repeating that failure on other sectors. If these paths leave keys
unresolved, Auto resumes deferred SEN captures and candidate lists. These priorities are
heuristics, not a guaranteed shortest-time search. If reader interaction is needed,
Auto explains how to continue with mfkey32; it does not start a reader capture itself.
Stop preserves confirmed keys and partial reads. The scan and Auto share a session
containing the PRNG profile, confirmed rejections, calibration, captures and measured
checking costs for the current connection. Radio errors do not reject keys. A new scan
or connection starts a fresh session; confirmed keys remain in **Known card keys**.

During attacks, dictionary searches, card reads/writes and sniff captures, ChameLab
prevents automatic sleep and keeps the screen on. The protection ends when the last
operation finishes, including cancellation cleanup and error handling. Android and
iOS keep the screen awake while the app is in the foreground. Browsers use the
Screen Wake Lock API where available and restore the lock when the tab becomes
visible again during an active operation; browser or battery policies can deny it.
Linux desktop builds use `systemd-inhibit` (systemd/logind); macOS uses `caffeinate`.

## Reusing recovered keys

Nested, static nested, and hardnested first try the current card's known unique
keys for each missing sector key, checking both A and B independently. Each
successful authentication raises that key's priority for subsequent checks in
the recovery run; keys with more successful uses are tried first. An attack
runs only if those keys do not authenticate. Each confirmed key is immediately
saved to **Known card keys** under the card's full UID and becomes available for
subsequent sectors. A final pass tries newly found keys on earlier unresolved
sectors without repeating combinations already rejected by the card. RF errors
are retried and are not remembered as wrong keys.

## Static encrypted nested

Choose **Static encrypted nested** in the card or target-card recovery panel
for FM11RF08S and compatible backdoored MIFARE Classic cards. A known sector
key is not required. This manual method starts with SEN collection and does not
search saved UID keys or factory-key dictionaries. Keys already confirmed in the
current dump are retained, and only missing keys are recovered.
ChameLab tries backdoor keys `A396EFA4E24F`, `A31667A8CEC1`,
`518B3354E760` and `73B9836CF168`, collects the static encrypted nonces, calculates candidates
locally, and checks them on the card in batches. Before calculating candidates,
a second capture must confirm that every unknown key's nonce, ciphertext and
parity are stable. Accepting a backdoor key alone does not establish support for
SEN: ordinary backdoored cards with changing nonces stop with an explanation
instead of checking thousands of impossible candidates. RF08S seed filtering prioritizes
candidate pairs; remaining candidates are tried if that filter does not find a
key. This managed solver works on every platform and requires firmware commands
2014 and 2015. Keep the card on the reader throughout recovery. Stop preserves
recovered keys; an in-flight collection or key batch finishes before stopping.

The solver streams recovered states, uses table-based key rollback and seed
filtering, and checks the last parity bit directly. Reproducible CPU benchmarks
and validation are in [benchmarks/static-encrypted](../benchmarks/static-encrypted/README.md).

## Hardnested

Hardnested recovery is available for hardened-PRNG MIFARE Classic cards when at
least one key is known. Load known keys or recover one, then choose **Hardnested**.
The app collects encrypted nonces and validates a recovered key against the card.

All platforms use `ManagedHardnestedEngine`, a fully managed C# port of Proxmark3
commit `1b71dfbbd4c156c34c02cfdd9140470d97d1336c`. Portable SIMD has a scalar
fallback. The same sources run on Windows, Linux, macOS, Android, iOS and .NET
WebAssembly; hardnested adds no native library, C compiler, NDK, standalone
Emscripten SDK or compression library requirement to the app build.

Desktop and mobile calculations use a background task with cooperative
cancellation and progress. Browser calculations run in a separate .NET Web Worker
without starting Avalonia; Stop terminates that worker immediately. No server,
SharedArrayBuffer or cross-origin isolation headers are needed. Acquisition
cancellation still waits for the device's current response.

State tables and intermediate pages are compact and shared. Memory and execution
time depend on the capture; more distinct nonce prefixes usually reduce the
remaining search. Devices still need sufficient free memory for recovery.

Build normally with the .NET SDK and the app platform's workload:

```bash
dotnet build ChameLab.Desktop -c Release
dotnet build ChameLab.Android -c Release
dotnet build ChameLab.iOS -c Release -r ios-arm64  # on macOS
dotnet publish ChameLab.Browser -c Release
```

The browser publish uses .NET's own AOT toolchain. iOS device installation still
requires Apple signing. Tables are embedded in the shared assembly and cannot be
omitted by a missing platform-specific packaging step.

Source provenance, licensing and table regeneration are documented in
[Crypto/Hardnested/NOTICE.md](ChameLab.Core/Crypto/Hardnested/NOTICE.md). Run the tests
with `dotnet test ChameLab.Tests -c Release`. Reproducible performance and browser
worker checks live in [../benchmarks/hardnested](../benchmarks/hardnested).
The Python CLI retains its existing native solver.

## Web Serial (browser)

The WASM build cannot use `System.IO.Ports` - browsers only reach USB-serial
devices through the Web Serial API. [`wwwroot/serial.js`](ChameLab.Browser/wwwroot/serial.js)
bridges `navigator.serial`, and [`WebSerial.cs`](ChameLab.Browser/WebSerial.cs)
wraps it as an `ITransport`. Clicking **Rescan** lists already-granted ports and,
if none, opens the browser's port chooser (ports granted this way persist for the
origin). Requires a Chromium browser (Chrome/Edge) over `https://` or
`http://localhost`; Firefox/Safari do not implement Web Serial.

## Web Bluetooth (browser)

Where the browser has `navigator.bluetooth` (Chrome/Edge on Windows, macOS,
ChromeOS and Android), the connect page shows a **Pair over Bluetooth** button that opens
the browser's device chooser, filtered to Chameleons. [`wwwroot/ble.js`](ChameLab.Browser/wwwroot/ble.js)
talks to the Nordic UART Service and [`WebBluetooth.cs`](ChameLab.Browser/WebBluetooth.cs)
wraps it as an `ITransport`. A page cannot scan in the background, so picked
devices are listed whether or not they are awake; connecting to a sleeping one
times out with a hint to wake it. Devices picked earlier are listed again after
a reload only where the browser implements `getDevices()`. Writes go out in
20-byte chunks because the page cannot see the negotiated MTU. Firmware updates
are not available over Web Bluetooth.

## Status

- Desktop builds and runs.
- Browser builds and runs; the `wasm-tools` workload is required so SkiaSharp's
  native assets are linked, and DevTools is omitted (not WASM-safe).
- Android/iOS build once their platform SDKs are present (API level / macOS).

## Bluetooth LE (mobile)

Android and iOS connect wirelessly over the firmware's Nordic UART Service
(`6E400001-…`). The shared implementation lives in [`Mobile/BleTransport.cs`](Mobile/BleTransport.cs)
and is compiled into both heads. The scanner matches devices whose name starts
with "Chameleon" or that advertise the Nordic UART service.

- Android: permissions are declared in the manifest and requested at runtime
  (`BLUETOOTH_SCAN`/`BLUETOOTH_CONNECT` on API 31+, location on ≤30).
- iOS: `NSBluetoothAlwaysUsageDescription` is set in `Info.plist`.

## Follow-ups

- Light-theme polish and localization.
