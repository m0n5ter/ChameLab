# Change Log
All notable changes to this project will be documented in this file.
This project uses the changelog in accordance with [keepchangelog](http://keepachangelog.com/). Please use this to write notable changes, which is not the same as git commit log...

Releases are tagged with the ChameLab version, which goes up with every release (v1.0.7 on).
The firmware has its own version in `firmware/VERSION` (v2.3.2-cl on), bumped only when the firmware changes.

Each release (v1.4.35 on) opens with `### Summary`, up to three of its most important changes, followed by `### Details`, the full list. The release announcements in Telegram and Discord and the download page show the summary with a link to this file.

## [unreleased][unreleased]

## [v2.1.99][2026-12-30] · firmware v2.6.63-cl

### Summary

 - Firmware & ChameLab: **Per-slot HF settings & faster slot loading** - store MIFARE Classic and Ultralight / NTAG emulator settings per slot without rewriting cards, preserve them in backups and exports, and load HF card details on demand to reduce Bluetooth traffic.
 - Firmware: **Button cloning & HF in-field switching** - Read then emulate UID now scans HF and LF on every press, adds and selects detected cards in the active slot, and refreshes the app; HF "In the field" mode now switches cards on schedule even across brief reader field drops.
 - ChameLab: **Slot editor & Android connection fixes** - show saved card names and destination folders in save notifications, fall back to the slot nickname for single unknown cards, and fix Android USB auto-reconnect after manual disconnect and clean disconnect on Back-twice exit.

### Details

 - Firmware: HF cards now switch on schedule in "In the field" mode when a reader briefly drops the field between polls.
 - Firmware: Read then emulate UID now scans HF and LF on every button press, adds each detected card to the active slot, selects it, and refreshes the connected app.
 - Firmware & ChameLab: MIFARE Classic and Ultralight / NTAG emulator settings now belong to the slot, so changing them no longer rewrites the cards; ChameLab preserves both sets of settings in backups, slot copies, and profile exports.
 - ChameLab: The slot editor now loads HF card details on selection, reducing Bluetooth traffic when opening slots with multiple cards.
 - ChameLab: Manually disconnecting a USB device on Android now keeps it disconnected when the Connect screen is recreated.
 - ChameLab: The slot editor now uses the slot nickname when opening or saving a single unknown card without profile metadata.
 - ChameLab: On Android, pressing Back twice to exit now waits for the Chameleon to disconnect.
 - ChameLab: Saving a card or a copy from a slot now shows the saved name and destination folder in a green notification.

## [v2.1.98][2026-12-28] · firmware v2.6.62-cl

### Summary

 - Firmware: **Flash & wake reliability** - run startup profile cleanup incrementally, add safe FDS wait timeouts, prevent legacy HF conversion or save errors from blocking slot switching or sleep, and ensure buttons and USB always wake BLE advertising.
 - ChameLab: **Connect page spacing** - apply consistent padding across expandable sections on the Connect page, including DFU firmware installation.

### Details

 - Firmware: Run startup profile cleanup incrementally between main loop iterations so a delayed flash deletion cannot block buttons, USB, or sleep.
 - Firmware: Add safe timeouts to synchronous FDS waits without resetting on Peer Manager delete errors; prevent failed legacy HF compact conversions or persistent save errors from blocking slot switching or standby, and ensure button presses or USB power always enable BLE advertising.
 - ChameLab: Add consistent padding to the expandable sections on the Connect page, including DFU firmware installation.

## [v2.1.97][2026-12-28] · firmware v2.6.61-cl

### Summary

 - ChameLab: **Lighter Windows release (pure-C# installer)** - replace Inno Setup with a built-in C# installer/uninstaller and NativeAOT size optimizations, cutting the Windows download from ~109 MB to ~71 MB while keeping Hardnested recovery fast.
 - Firmware & ChameLab: **EM4305 LOGIN capture & trace** - fix early EM4305 LOGIN reply capture in firmware and add `lf em 4x05 check --trace` to diagnose password checks.
 - ChameLab: **Website screenshots & Add card fix** - refresh all 15 website and guide screenshots to the current UI and hide the empty MIFARE DESFire section on the Add card screen.

### Details

 - ChameLab: Replace Inno Setup on Windows with a pure-C# self-installer and uninstaller and enable NativeAOT size optimizations for Desktop builds (keeping hot Hardnested loops speed-optimized), reducing the Windows release from ~109 MB to ~71 MB while preserving seamless upgrades from existing installations.
 - Firmware & ChameLab: Fix early EM4305 LOGIN reply capture in firmware and add `lf em 4x05 check --trace` to diagnose password checks with timing and decoder output.
 - ChameLab: Fix the MIFARE DESFire and card parser panels remaining visible with an empty header on the Add card screen when no card form is open.
 - Website: Refresh all 15 desktop screenshots on the home page and user guide to reflect the current ChameLab interface (new logo, battery and storage meters, expanded tools, inline folders, 3-mode card switching, and LED brightness).

## [v2.1.96][2026-12-28] · firmware v2.6.60-cl

### Summary

 - Firmware & ChameLab: **LED brightness setting** - adjust slot and animation LED brightness (10-100%, CIE 1931 curve) with live preview, CLI `hw settings brightness`, and device backup support.
 - ChameLab: **eMRTD reader & image dialogs** - read contactless biometric passports and view portraits with the new eMRTD Lua plugin and Proxmark3-compatible `hf emrtd info` / `hf emrtd dump` commands.
 - ChameLab: **Storage indicator, downloads & fixes** - show used storage percentage with an 85%+ alert, fix iOS file/plugin ZIP import hangs, redesign the downloads page, and fix the NFC field generator button label.

### Details

 - ChameLab: Rename the "Toggle NFC field detector" button action label to "Toggle NFC field generator" across all languages to match what the firmware actually does.
 - ChameLab: The download page now has release and platform tabs, with firmware and plugins available across platforms. Tagged releases also go to dev. macOS and iOS keep their previous downloads until the new Apple build is ready.
 - ChameLab: Show used device storage percentage instead of free space in the header and Chameleon page, highlight the storage meter in red when nearly full (85%+), and display remaining free KiB on the Chameleon page card.
 - ChameLab: Fix file and plugin ZIP import hanging on iOS by using a native document picker with `asCopy: true`, background `NSFileCoordinator` reads, and topmost view-controller presentation.
 - ChameLab: Read contactless eMRTDs and display portraits with the eMRTD reader Lua plugin. Added image dialogs and Proxmark3-compatible `hf emrtd info` and `hf emrtd dump` commands.
 - Firmware & ChameLab: Add a perceptual (CIE 1931) LED brightness setting affecting slot indicators and all LED animations (commands `1910-1911`, CLI `hw settings brightness`, device backup support, and a 10-100% step-10 live-preview stepper in Chameleon -> Device settings).

## [v2.1.95][2026-12-27] · firmware v2.6.59-cl

### Summary

 - Firmware: **Field wake-up card switching** - fix LF and HF multi-card switching after sleep and when waking from a reader field.

### Details

 - Firmware: Fix LF and HF multi-card switching after waking from sleep or a reader field: preserve native LF profile cycling state when entering tag mode (and restore the LF PWM sequence without clearing profile mode or marking the buffer dirty), and start and process HF tap debounce and card switching immediately during wake-up instead of waiting for BLE startup and boot LED animations.

## [v2.1.94][2026-12-27] · firmware v2.6.58-cl

### Summary

 - ChameLab: **Inline expandable folders** - expand folders directly inside the Cards and Dictionaries lists, with automatic expansion of matching folders during search and filtering.
 - ChameLab: **MIFARE Classic recovery** - seed Nested directly from confirmed `0x64/0x65` backdoor keys when SEN nonces are not static, and streamline Darkside capture with separate `CantFixNt` reporting.
 - ChameLab: **Console command hints** - scroll long command suggestion bars horizontally in Tools -> Console, including with the mouse wheel.

### Details

 - ChameLab: Make folders in the Cards and Dictionaries lists expandable inline so clicking a folder reveals its cards, dictionaries, and nested subfolders in place, and automatically expand matching folders during search and filtering (including recursive matches by name, UID, card type, frequency band, key length, or hex key).
 - ChameLab: Improve MIFARE Classic key recovery on `0x64/0x65` backdoor and weak-PRNG cards: use a confirmed `0x64/0x65` backdoor key directly as a Nested seed when SEN nonces are not static (such as FM11RF08), remove the redundant `syncMax = 2` Darkside pre-check so the first `syncMax = 15` capture is used directly, and report `CantFixNt` nonce-sync failures separately without caching the card as not vulnerable to Darkside.
 - ChameLab: Add horizontal scrolling (with mouse-wheel support) to the command hints area in Tools -> Console.

## [v2.1.93][2026-12-26] · firmware v2.6.58-cl

### Summary

 - ChameLab: **MIFARE DESFire** - read DESFire cards over persistent ISO 14443-4 sessions, inspect applications/files, and parse transit cards via Metrodroid.
 - Firmware & ChameLab: **Per-card LED colors & faster wake-up** - follow the active card's LED color, speed up wake-up emulation, and improve mfkey32 in multi-HF slots.
 - Firmware & ChameLab: **LF validation & fixes** - live LF card ID checks, reliable Indala/IDTECK PSK1 reads, Jablotron T5577 fix, and direct DFU updates.

### Details

 - ChameLab: Add MIFARE DESFire reading (`hf des read`, updated `hf des info`, and GUI "Read DESFire"), versioned `CardSaveExtra.Desfire` snapshots with collapsible application/file inspection, `card.desfire` Lua plugin bridge, and Metrodroid DESFire transit card parsing (ORCA, Clipper, Opal, Myki, HSL, IstanbulKart, Leap, Hop Fastpass, and more).
 - Firmware: Add persistent ISO 14443-4 T=CL session support (command `2901`) on ChameleonUltra with PCD/PICC chaining, WTX handling, and connection-scoped lifecycle cleanup.
 - Firmware: Fix ISO 14443-4 reader-side response chaining in `HF14A_4_READER_APDU` (command `6004`): check the `0x10` chaining bit and invert the `R(ACK)` block number (upstream PR #485).
 - Firmware: Speed up tag emulation startup on wake-up by skipping the bootloader CRC check when waking from System OFF, starting emulation before Bluetooth initialization, omitting the 60 ms reader-shutdown delay when not leaving reader mode, and using the non-interrupt CC310 crypto library build (ported from upstream PRs #514 and #515).
 - Firmware & ChameLab: Store each card's LED color in slot profile metadata and follow the active card's color on the slot LED and in the ChameLab UI when "Card" LED color mode is selected (commands `1908`/`1909`).
 - Firmware & ChameLab: Fix mfkey32 nonce collection for profile-backed HF slots by pausing HF card cycling while detection is active, show both MIFARE and Ultralight emulator settings in mixed HF slots, and show all slot cards in slot pickers.
 - Firmware & ChameLab: Relocate conflicting ChameLab command IDs to reserved ranges (`2900` and `3900-3906`).
 - ChameLab: Remove automatic device backup and restore around firmware updates so flashing goes straight to DFU. Manual device export and import on the Chameleon page remain available.
 - ChameLab: Add live and pre-write LF card ID validation in the card editor, writer, and T55xx write paths for Indala (`A0 00 00 00` preamble), IDTECK (`49 44 54 4B` preamble), Jablotron (first byte `00-7F`), PAC / Stanley (7-bit ASCII bytes), EM410x Electra (extension cannot be a valid EM410x frame), Farpointe / Pyramid (preamble, odd parity, CRC-8), Paradox (framing, Manchester, checksum), HID Prox (supported Wiegand formats and field limits), and ioProx (framing, checksum, and header match).
 - ChameLab: Remove the "Copy source card password" button from the LF writer, save both the old and new ID/password pairs to known card keys during T55xx/EM4305 writes, and export both the old and new passwords from the post-write Save keys menu (disabled when neither password exists).
 - Firmware: Fix Jablotron T5577 cloning by using standard Basic Mode Bi-phase modulation (`0x00150050` / `0x00150040`) with bitwise-inverted frame blocks so T5577 emits Jablotron's inverted diphase waveform, and ensure random Jablotron IDs keep bit 7 of byte 0 clear.
 - Firmware: Read Indala and IDTECK PSK1 tags with a single contiguous EasyDMA SAADC capture (4 full frames in `g_lf_capture_buf`) instead of 2048-sample IRQ streaming, avoiding BLE buffer-boundary phase drops and heap queue races; also extend `write_t55xx` field power-up delay to 10 ms.
 - ChameLab: Set the matching MIME type when saving files on Android so duplicate filenames keep their extension (for example `chamelab-backup (1).json` instead of `chamelab-backup.json (1)`).
 - ChameLab: Switch website, release feed, QR share, and AltStore links to `chamelab.net`.

## [v2.0.92][2026-12-24] · firmware v2.5.56-cl

### Summary

 - ChameLab: **Firmware updates** - clearer DFU error messages, retry or skip a failed backup, and install a DFU ZIP from Connect when the device cannot connect.

### Details

 - ChameLab: Explain DFU rejections and report an unconfirmed installation if the final command times out. Check for application-only ZIPs before entering DFU.
 - ChameLab: If a firmware update backup fails, retry the backup or install without it. If the device cannot connect, open Connect and install a DFU ZIP directly over USB or Bluetooth.

## [v2.0.91][2026-12-24] · firmware v2.5.56-cl

### Summary

 - ChameLab: **Firmware updates** - back up active slots with more than eight LF cards and retry failed Bluetooth transfers on Android and iOS.
 - ChameLab: **Slots** - open the slot list in narrow layouts and dim the entire screen behind card selection and removal dialogs.

### Details

 - ChameLab: Skip the legacy LF cycle position check during backup and save the full list of stored LF profiles.
 - ChameLab: Retry a firmware block up to twice if the bootloader reports a size or checksum mismatch. Use 20-byte Bluetooth packets on the final attempt.
 - ChameLab: Dim the entire screen when choosing a saved card for a slot or confirming its removal.
 - ChameLab: Show the slot list when opening the Slots tab in narrow layouts.

## [v2.0.90][2026-12-23] · firmware v2.5.56-cl

### Summary

 - ChameLab: **Lua plugin API** - edit dictionary keys and access known card keys and passwords.
 - ChameLab: **Slot card removal** - confirm removal of a selected HF or LF card from its slot.

### Details

 - ChameLab: Extend the Lua plugin API with in-place dictionary key editing, paged reads, rename, move and delete, and access to Known card keys and passwords.
 - ChameLab: Ask for confirmation before removing a card from an emulation slot.

## [v2.0.89][2026-12-23] · firmware v2.5.56-cl

### Summary

 - ChameLab: **Legacy upgrade compatibility** - restore multi-card LF slots after upgrading from 1.x to 2.0 and support connecting to and updating older firmware.
 - ChameLab: **Live card switching** - keep the active HF and LF card highlighted while the reader's RF field is active.

### Details

 - Firmware: Report automatic HF and LF card switches through live device state events while the RF field is active.
 - ChameLab: Update the active card highlight during in-field switching.
 - ChameLab: Allow connecting, loading device settings and updating firmware from legacy firmware (such as v2.0.0) by falling back to defaults when commands like `GetSleepTimeout` are unsupported.
 - ChameLab: Restore the display of legacy multi-card LF slots after upgrading from 1.x to 2.0, preserving card order, frequencies, and switching settings.

## [v2.0.88][2026-12-23] · firmware v2.5.55-cl

### Summary

 - ChameLab: **Known card keys** - automatically learn keys and passwords from library cards and synchronize them, including sector positions, across devices.
 - ChameLab: **Slot loading and navigation** - replace or append saved cards in occupied slots, open the active slot and resume the selected tool directly from navigation.
 - Firmware: **ISO14443-A compatibility** - improve emulation with readers that briefly interrupt the RF field during card selection.

### Details

 - ChameLab: selecting Slots from another page opens the active slot, and selecting Slots again returns to the slot list.
 - ChameLab: selecting Tools from another page resumes the open tool. Selecting Tools again returns to the tool list.
 - ChameLab: learn known card keys from existing library cards, imported, QR-shared, synchronized and written cards, and synchronize learned keys, sector positions and passwords across devices.
 - ChameLab: fixed loading saved HF and LF cards into occupied slots and added a choice to replace all cards in the same band or append the new card.
 - Firmware: improved ISO14443-A emulation compatibility with readers that use short RF pauses during card selection. In the affected REQA/SELECT sequence, readers may need one additional poll (about 5 ms).

## [v2.0.87][2026-12-22] · firmware v2.5.54-cl

### Summary

 - ChameLab: **Multi-HF and unlimited Multi-LF profiles** - paginated HF/LF card lists with 3 switching modes, compact HF storage, FDS meters, and card GUID/name metadata.
 - ChameLab: **Lua card parsers and Metrodroid** - read-only Lua parser plugins with the Metrodroid parser, Metrodroid JSON key export, and faster MIFARE Classic Auto recovery.
 - ChameLab: **Hardware, LF protocols, and safety** - button wake lock, Paradox LF support, block 0 write checks, HID Prox P10004 / PAC / Viking fixes, and USB stability.

### Details

 - ChameLab: validate MIFARE Classic block 0 structure before writing to magic cards (checking UID length mismatch, BCC, SAK cascade bit, ATQA validity, and SAK/ATQA changes), showing an inline warning when the target is known, a confirmation dialog before writing in the GUI, and a `--force` safety guard in `hf mf clone` and `hf mf wrbl --blk 0`.
 - Firmware: fixed PAC reading with inter-frame gaps or alternating polarity and Viking reading with gaps or missed comparator edges.
 - ChameLab: added Paradox LF card reading, automatic detection, emulation, T5577 writing with verification, raw frame and facility/card-number editing in the GUI and CLI.
 - ChameLab: tapping Cards or Dictionaries in the bottom navigation opens the current folder from an editor, then moves up one folder per tap. Selecting a library root or folder in the navigation pane opens that folder directly. When the list and editor are visible side by side, folder navigation keeps the editor open.
 - ChameLab: use themed popup shadows for dialogs and center card and dictionary dialogs over the entire dimmed window.
 - ChameLab: enable mouse, keyboard, and touch selection in hex input fields, with a context menu for copying, cutting, pasting, deleting, and selecting all.
 - ChameLab: prevent adding the same card GUID to a slot more than once and hide existing cards from the slot card picker.
 - Firmware: preserve all 37 transmitted bits when reading, emulating, and writing HID Prox P10004 cards to T55xx. For older saved P10004 IDs without the six additional frame bits, construct a frame that auto-detects as P10004.
 - ChameLab: play sound and vibration feedback when tag writing finishes (on success or failure, silent on cancel) across MIFARE Classic, Ultralight/NTAG, T55xx, EM4305, Gen4, PCF7931, and plugin write dialogs.
 - ChameLab: keep the device awake continuously across the entire firmware update flow (download, pre-update backup export, flashing, reconnect, and post-update restore, including deferred restore on reconnect) as well as manual device backup export and import.
 - Firmware: fix false dirty-CRC detection when saving active slots with 125 kHz Multi-LF profiles, eliminating `LfSetSlotProfiles` / `LfSetProfileMode` revision conflict errors, unnecessary FDS flash writes/GC, and potential card overwrites during cycling; skip redundant slot reloads on intermediate multi-page profile writes.
 - ChameLab: speed up dashboard, slot list, slot opening, and Multi-HF/LF profile saves by skipping redundant legacy LF/HF dump reads and duplicate storage-stats/live-refresh passes, reusing returned revisions/keys after saves and selection, and caching slot card name lookups in memory.
 - ChameLab: pass the card's HID Prox Wiegand format ID as the scan format hint when verifying T55xx writes, fixing false read-back mismatches on formats that share a bit length with an earlier auto-detect format (such as 37-bit P10004 vs H10302).
 - Firmware: compute FDS storage statistics directly from valid data pages when undefined flash pages or corrupt record tails are present (healing corrupt headers via GC when idle), and erase undefined FDS pages during factory reset so full flash capacity is recovered.
 - ChameLab: allow saving card profiles and importing device backups to proceed when storage statistics are unavailable instead of aborting on preflight errors.
 - Firmware: add an optional button wake lock (settings v8, commands `1906-1907`) that ignores accidental single button presses or held buttons from deep sleep without lighting LEDs or starting BLE, unlocking on a quick double press of any button or immediately on HF/LF reader fields and USB.
 - ChameLab: add the Button wake lock toggle in device settings, device backup support, and the `hw settings btnlock` CLI command.
 - ChameLab: validate incomplete Gen4 and PCF7931 hex fields and NDEF edits without throwing exceptions during normal input; debounce manifest name updates in the Lua editor and parse the JSON in the background.
 - ChameLab: fix input lag when editing scanned or saved UID-only HF cards by avoiding repeated hex parsing and exceptions for incomplete UIDs during rendering; retain the sector grid, dictionary rows, and memory editor during card edits, and avoid rebuilding unchanged NDEF and parser results.
 - Firmware: fix USB command timeouts after idle or slot/field activity by reference-counting HFXO through `nrf_drv_clock` across HF/LF emulation, enabling the nRF52840 USBD Anomaly 211 workaround with SOF wake on suspend, and handling CDC RX/TX arming, USB reset, and frame parser resets.
 - ChameLab: assign persistent GUIDs to existing library cards with missing or invalid IDs when upgrading the database.
 - Firmware: store optional per-card metadata pages (16-byte GUID and up to 32-byte UTF-8 name) in v3 profile roots (`4923-4924` / `5924-5925`) for exact card identification across devices.
 - ChameLab: save card GUID and name onto the Chameleon for HF and LF profiles; match cards with a stored GUID strictly by ID without content/UID fallback and show the device-stored name when absent from the local library.
 - Firmware: add Multi-HF and unlimited Multi-LF runtime switching with three modes (Each tap, timed In the field with dwell/bursts and silence gap, and Manual) and `.noinit` RAM position retention across System OFF; add `4921-4922` / `5922-5923` mode commands, WDT feeding during FDS writes/GC, and compact conversion in shadow mode.
 - ChameLab: add 3-mode card switching controls (`Each tap`, `In the field`, `Manual`), an `Emulate` active-card button, live cycling indicator, and `hf/lf profiles mode` CLI commands for Multi-HF and unlimited Multi-LF slots; fix slot-tile multi-card counts, live FDS usage bar, slot/emulator state sync, and backup compatibility with older firmware.
 - ChameLab: use paginated storage for LF list edits without the eight-card limit, retaining the existing card-list interface and migrating legacy cards, order, frequencies and current index on the first edit.
 - ChameLab: prevent HF card-list flicker after adding or removing cards by retaining rows and the selected editor during autosave and live refresh.
 - ChameLab: use the existing LF card-list layout for both HF and LF, with drag reorder, Add/Edit/Save/Copy/Delete actions and automatic list saving; remove the separate Stored profiles panels.
 - ChameLab: serialize desktop USB requests until each response arrives, fixing command timeouts while loading the dashboard after automatic connection.
 - ChameLab: persistent HF/LF profile lists with explicit card selection, drag reorder, per-card LF frequencies and memory estimates in the slot editor; add `hf profiles` and `lf profiles` CLI commands.
 - Firmware: save profile lists atomically with paginated storage, revision checks and interrupted-upload cleanup; card count is limited by available flash instead of eight entries.
 - ChameLab: device backups and slot copying retain complete profile lists, HF emulator data and selected indexes; version 1 backups remain readable.
 - Firmware: compact HF slot storage for Classic, Ultralight/NTAG, ISO14443-4 and SEOS, retaining support for existing raw records.
 - Firmware: preserve unsaved slot data on flash write failures and report failed saves to the client.
 - ChameLab: show available FDS storage next to the battery, with two circular gauges on the device dashboard and stacked horizontal meters in the window header; shorten battery condition labels, and show per-slot storage sizes with `hw storage`.
 - Firmware: make USB power breathing and USB port running LED animations respect the LED animation setting (disabled in Minimal and None modes, showing the active slot LED instead).
 - ChameLab: add a High contrast toggle below the theme selector in Settings.
 - ChameLab: synchronize iOS bundle versions and AltStore / SideStore update sources for both stable and development builds to prevent repeated or missed updates.
 - ChameLab: add Lua card parser plugins (`cardParser` manifest flag, `can_parse` / `parse` read-only sandbox callbacks) that automatically decode saved, scanned, and slot cards in the editor and CLI (`plugin parse`), plus the Metrodroid card parser plugin (`metrodroid-card-parser.zip`).
 - ChameLab: show concise, wrapping Auto recovery results with elapsed time, methods and recovered key counts.
 - ChameLab: automatic MIFARE Classic key recovery skips unprofitable cross-sector key checks using measured recovery time and key reuse frequency.
 - ChameLab: export MIFARE Classic card keys to Metrodroid JSON files.
 - ChameLab: add a slot layout option below the language setting for switching between two columns and a list.

## [v1.15.86][2026-12-18] · firmware v2.4.47-cl

### Summary

 - ChameLab: **Lua card tools** - inspect saved dumps, read emulator slots and Ultralight/NTAG cards, save cards to the library, open dump files, and export reports.
 - ChameLab: **Mobile interface** - reduce scrolling pauses on Android and iOS and fix dropdown opening on Android.
 - ChameLab: **Web Bluetooth firmware updates** - transfer larger packets and retry with smaller packets when needed.

### Details

 - ChameLab: Lua plugins with library read permission can retrieve saved card dumps and identify unread blocks or pages.
 - ChameLab: Lua plugins can read emulator slots and Ultralight/NTAG cards, save cards to the library, and use dialogs to open dumps and export reports.
 - ChameLab: speed up firmware updates over Web Bluetooth with larger packets and automatically retry with smaller packets when needed.
 - ChameLab: shorten the input wait during inertial scrolling on Android and iOS to reduce pauses and jumps.
 - ChameLab: fix opening Android dropdowns while preserving their width and compact right margin.
 - ChameLab: fix a binding error in the card writing dialog opened from Tools.
 - ChameLab: pin the iOS build to the .NET workload set compatible with Xcode 27.2.

## [v1.15.85][2026-12-17] · firmware v2.4.47-cl

### Summary

 - ChameLab: **iOS startup fix** - build the iOS app on .NET 11 (`net11.0-ios`, CoreCLR, iOS 15.0+) to fix Mono 10 startup crashes on iPhone, while keeping Android and all other platforms on .NET 10.

### Details

 - ChameLab: build the iOS app on .NET 11 (`net11.0-ios`, CoreCLR, iOS 15.0+) on top of the shared `net10.0` libraries to fix Mono 10 AOT/interpreter startup crashes on iPhone, while keeping Android (Mono, API 23+) and all other targets on .NET 10.
 - ChameLab: update iOS minimum OS metadata in `Info.plist`, `ChameLab.iOS.csproj`, and AltStore source generation to `15.0`, and remove the Mono `MtouchInterpreter` workaround.

## [v1.15.84][2026-12-17] · firmware v2.4.47-cl

### Summary

 - ChameLab: **iOS startup fix** - fix a startup crash on .NET 10 iOS caused by missing Mono Full AOT `gsharedvt` wrappers by enabling the Mono interpreter fallback while keeping AOT compilation enabled.
 - ChameLab: **Dropdown popup sizing and scrolling** - keep stretched dropdown popups matched to the control width while scrolling and prevent dropdown scroll gestures on Android from scrolling the page behind them.

### Details

 - ChameLab: fix an iOS startup crash on .NET 10 caused by missing Mono Full AOT `gsharedvt` wrappers by enabling the Mono interpreter fallback (`MtouchInterpreter=-all`) while keeping AOT compilation enabled.
 - ChameLab: lock the popup width of stretched `ComboBox` controls (including plugin action lists) to the control width so virtualized items no longer resize the popup while scrolling.
 - ChameLab: disable scroll chaining and isolate touch and wheel scroll gestures inside `ComboBox` popups, and close open popups if an ancestor `ScrollViewer` scrolls so they never detach on Android.
 - ChameLab: replace repeated browser platform checks and HTTP client setup with named `PlatformLimits` flags and a shared `AppHttp` factory.

## [v1.15.83][2026-12-16] · firmware v2.4.47-cl

### Summary

 - ChameLab: **Android compatibility and layout** - return to .NET 10 with Mono and API 23+ support to fix startup crashes, and improve layout around system bars and display cutouts.
 - ChameLab: **Lua HF/LF slot management** - upload saved or in-memory cards, clear HF/LF slot sides, and configure multi-card LF switching, with new Device Demo examples.
 - ChameLab: **Recovery stability** - fix unsupported-platform errors in web Auto recovery and preserve partial results when stopping MIFARE Classic key recovery.

### Details

 - ChameLab: add Lua APIs and Device Demo examples for loading library or in-memory HF/LF cards into slots, clearing HF/LF sides, and uploading ordered LF lists with selectable switching modes.
 - ChameLab: reserve space for the slot strip and HF/LF summary on the Chameleon page while slots load.
 - ChameLab: enable edge-to-edge layout on older Android versions and keep controls clear of system bars, window title bars, and display cutouts.
 - ChameLab: keep partial MIFARE Classic results without showing a cancellation error when stopping automatic key recovery.
 - ChameLab: return to .NET 10 (Mono on Android, API 23+) to fix startup crashes on older Android devices.
 - ChameLab: fix `Arg_PlatformNotSupported` errors in the web app during MIFARE Classic Auto recovery and SHA-256 hashing by using async known-key queries and managed BouncyCastle SHA-256.

## [v1.15.82][2026-12-15] · firmware v2.4.47-cl

### Summary

 - ChameLab: **Android startup & background stability** - prevent crashes when slot polling is canceled, connection state changes, or device queries fail during navigation, slot switching, or disconnection.
 - ChameLab: **Safer error handling across pages** - report failures cleanly instead of closing on QR/link imports, card comparisons, saving slots, HF recovery, dictionary paging, and sync.

### Details

 - ChameLab: prevent crashes when background slot polling is canceled, a device query fails, or connection state changes during navigation, slot switching, or disconnection.
 - ChameLab: report errors without closing the app across page navigation, card/dictionary actions, HF key recovery, sync operations, external links, QR/link card imports, comparison picking, and saving slots to the library. Fix a crash when discarding a card while a continuous scan result is checked against the library.

## [v1.15.81][2026-12-15] · firmware v2.4.47-cl

### Summary

 - ChameLab: **Lua MIFARE Auto-read** - add `chamelab.mifare.auto_read()` and an Auto-read MIFARE Classic dump example to Device Demo with dictionary selection, search options, and full dump reading.
 - ChameLab: **Lua MIFARE block and 1K reading** - add `chamelab.mifare.read_block()` and `read_1k()` plus Device Demo examples for single-block, dictionary-key, and full-dump reads.

### Details

 - ChameLab: add `chamelab.mifare.auto_read()` and an Auto-read MIFARE Classic dump example to the Lua Device Demo with dictionary selection, search options, full dump reading, and optional known-key/card saving.
 - ChameLab: add Device Demo examples for reading one MFC1K block and reading a card with explicitly selected dictionary keys.
 - ChameLab: add complete MIFARE Classic 1K dump reading with supplied sector keys to the Lua Device Demo, with block progress and explicit read failures.

## [v1.15.80][2026-12-14] · firmware v2.4.47-cl

### Summary

 - ChameLab: **PCF7931 lock config preset** - add a one-click button to set `0x1E=02`, `0x1F=02` and a lock-after-write toggle.
 - ChameLab: **Two-column emulation slot grid** - show all eight slots in two columns at any window width with compact headers, accent active borders, and gray empty bands.
 - ChameLab: **Library tile spacing** - restore horizontal spacing between tiles on the Cards, Slots, and Dictionaries pages.

### Details

 - ChameLab: add a one-click PCF7931 lock config preset (`0x1E=02`, `0x1F=02`) and a lock-after-write toggle.
 - ChameLab: restore horizontal spacing between tiles on the Cards, Slots, and Dictionaries pages.
 - ChameLab: arrange the eight emulation slots in two columns at any window width. The cards use a compact layout when the slot list is narrow, including beside the editor. Compact cards hide HF/LF badges and show slot numbers in a shaded header when all four rows fit. The active slot's header and its bottom divider use soft accent colors. The compact LED stripe is wider, and empty bands are gray in both layouts.

## [v1.15.79][2026-12-13] · firmware v2.4.47-cl

### Summary

 - Firmware v2.4.47-cl & ChameLab: **64-bit Indala (PSK1 RF/32)** support - reading, auto-scan, emulation, LF cycling, verified T55xx writing, and CLI commands.
 - ChameLab: **PCF7931 inline block editing and one-click unlock** - edit hex bytes directly in any block with per-block **Write** / **Write all** buttons, and reveal hidden sectors (`0x1E=00`, `0x1F=07`).
 - ChameLab: **Tools UI & version polish** - highlight the Add button in Tools, update tab description, and show `.dev.N` suffixes on local development firmware builds.

### Details

 - Firmware v2.4.47-cl & ChameLab: add reading, auto-scan, emulation, LF cycling, verified T55xx writing, and CLI commands for 64-bit Indala (PSK1 RF/32).
 - ChameLab: add inline per-block editing and immediate **Write** / **Write (N)** and **Write all (N)** actions to the PCF7931 memory grid, plus **Unlock all blocks (0x1E=00, 0x1F=07)** with automatic re-read when blocks are hidden (`RFB/RLB`) or numbering is assumed.
 - ChameLab: guard PCF7931 Block 0 PAC/BWP checks and skip-unchanged comparisons on confirmed numbering (`NumberedFromBlock1`), and track explicitly edited byte offsets in unread `HexBuffer` rows so single-byte edits never clobber untouched zero-filled siblings.
 - ChameLab: shorten and highlight the Add button in Tools and update the tab description.
 - ChameLab: display local firmware versions with the `.dev.N` suffix.

## [v1.15.78][2026-12-13] · firmware v2.4.46-cl

### Summary

 - ChameLab: **Lua plugins** extend Tools and the CLI. Import a ZIP or direct ZIP link, review its permissions, and run it. The built-in Lua editor can create, edit, and export plugins.
 - ChameLab: **API Demo** introduces forms, dialogs, and library access without a connected device. **Device Demo** shows HF scanning, slot selection, and other workflows with a connected Chameleon. Both ZIPs are in the GitHub release.
 - ChameLab: improve page margins and scrolling in Cards and Dictionaries.

### Details

 - ChameLab: align page margins, keep the main vertical scrollbars visible outside overflowing scroll areas, and give each Cards and Dictionaries list a single scroll area.

 - ChameLab: clear the Lua source editor without a binding error when no file is selected.

 - ChameLab: open the shared card writing dialog over Lua tools with the selected card, write settings, progress, and cancellation.

 - ChameLab: show plugin versions beside tile titles in compact green or orange status pills.

 - ChameLab: shorten the API Demo and Device Demo plugin descriptions for narrow tool tiles.

 - ChameLab: draw thin vertical scrollbars outside the compact scroll viewport without resizing it when they appear.

 - ChameLab: highlight the active slot with a soft accent fill in the shared slot picker.

 - ChameLab: support SVG plugin icons and include Lucide SVG icons in the API Demo and Device Demo packages.

 - ChameLab: add real nonce capture, MFKey32 recovery, MIFARE Classic attacks, and the existing card writing panel to the Lua Device Demo.

 - ChameLab: include the Lua API and Device Demo plugin sources in the repository with packaging instructions.

 - ChameLab: switch between two slots on RF taps in the Lua Device Demo.

 - ChameLab: allow Lua tools to select multiple dictionaries using the library's existing dictionary picker.

 - ChameLab: add a Lua API for scanning public ISO 14443-A card identifiers and activation metadata.

 - ChameLab: give the plugin action selector more prominence and group action inputs in an inset panel.

 - ChameLab: fix a crash in plugin pickers when rendering library colors, tighten choice labels and descriptions, left-align pills, remove redundant dialog button tooltips, and batch output updates to keep rapid reruns steady.

 - ChameLab: fix plugin input forms altering text and numbers with hex formatting, and accept spaced bytes from HexBox and decimal input in the current locale.

 - ChameLab: import tool plugins from direct ZIP URLs with download progress, cancellation, and the same validation and permission review as local files.

 - ChameLab: add Lua APIs for selecting card and dictionary folders with the library's shared folder picker, including empty and nested folders.

 - ChameLab: use the existing Emulator/Reader segmented selector style for plugin choice pills in tools and dialogs, and match the plugin output Wrap toggle to the Console tool.

 - ChameLab: refine Lua tool forms, output controls, and source editing. Select the first action on opening a tool, show run progress in the global activity bar, and show the Output section only when it has content.

 - ChameLab: fix language-changing plugins saving the preference without refreshing the visible interface after a tool or embedded-console run.

 - ChameLab: simplify Tool details with small permission breadcrumbs and one row of icon actions; remove the SHA display and previous-version/history controls from this panel.

 - ChameLab: create and edit tools in a Lua editor with file selection, line numbers, indentation, syntax checks, and ZIP export; GUI tool imports use local ZIP packages.

 - ChameLab: support original CUGUI catalog plugins through the CLI importer, reuse card/dictionary/slot pickers in plugin dialogs, and support dropdown, radio, and pill choices in tool forms and dialogs; card selection uses the dump comparer's full-height searchable picker and accepts a card on selection; improve details padding, full-page dimming, and primary button styling.

 - ChameLab: use HexBox for fixed byte parameters and HexEditor for byte dumps in imported tools; add permission-controlled theme/language preferences, dictionary access, and offline nested recovery APIs with examples covering the default ChameleonUltraGUI plugin catalog.

 - ChameLab: add a red Delete tool button inside Tool details and a named confirmation before deleting a tool and its saved tool data; tool dialogs use the shared app button styling.

 - ChameLab: show each imported plugin as its own tool alongside built-in tools; add Tools > Add tool, per-tool review/update/removal, and optional packaged PNG icons for tiles and headers.

 - ChameLab: add shared Lua plugin dialogs for slot selection, confirmation, text input, choices, progress, and live nonce collection with early finish; update the MFC1K plugin to use them, with native dialogs in Tools/embedded console and terminal prompts plus a batch action.

 - ChameLab: add an MFC1K Lua plugin that generates a random UID, uploads a blank card to a selected HF slot, captures reader authentications, recovers mfkey32 keys, and merges them into Known card keys; add permission-checked capture/recovery bindings, action timeouts, and cancellation-safe device state restoration.

 - ChameLab: add local Lua plugins with a Tools panel, generated action forms, shared CLI/console commands, reviewed package fingerprints and permissions, version rollback, bounded execution, plugin storage, and basic device/library metadata APIs.

## [v1.15.76][2026-12-09] · firmware v2.4.46-cl
### Summary
 - Firmware v2.4.46-cl: **Reliable HF emulation** - restore stock 14A/MFC emulation with PR #576 (7-bit HALT probe), add NFCT recovery, and raise FDT cap to 604 us
 - Firmware v2.4.46-cl & ChameLab: **PCF7931 support** - read and bytewise-write 125 kHz PCF7931 tags across CLI and Tools
 - ChameLab: **BLE & mfkey32 fixes, sorting** - linear multi-nonce matching, serialized BLE scan exit, and Newest/Oldest sorting

### Details
 - ChameLab: fix BLE command timeouts (such as `GetAppVersion` timing out after leaving continuous HF/LF scan for the Chameleon tab) by serializing BLE writes and requests and keeping canceled requests gated until the firmware finishes the in-flight command.
 - ChameLab: speed up multi-nonce mfkey32 recovery from quadratic pair brute-force to linear Bloom-filtered matching with incremental per-capture caching, and allow advancing in the Classic enrollment wizard as soon as at least one key is recovered while cancelling leftover background recovery on step exit.
 - ChameLab: add **Newest first** and **Oldest first** sort modes to both Cards and Dictionaries (persisting per-item creation timestamps across edits, manual reordering, and sync, and backfilling existing libraries on schema upgrade to v3).
 - ChameLab: rename the Classic key enrollment tool to "Классик под прописку".
 - Firmware v2.4.46-cl & ChameLab: add PCF7931 (Philips PIT) 125 kHz read and bytewise write support on Chameleon Ultra (commands `3038-3039`, CLI `lf pcf7931 read/write`, and a PCF7931 tool in Tools with block summary, 8x16 hex editor, password/write-protection checks, and read-after-write verification).
 - Firmware v2.4.46-cl: restore stock ISO14443-A and MIFARE Classic emulation with upstream ChameleonUltra PR #576 (stay silent on SELECT after a 7-bit HALT probe), rolling back the streaming Crypto1 and MF3.2 timing/state changes that broke compatibility with other readers.
 - Firmware v2.4.46-cl: recover immediately in-field and on `FIELD_LOST` when the nRF52840 NFCT peripheral completes or aborts a TX without `TX_FRAMESTART`, re-arm RX after standalone `RXERROR` frames, and raise the default `FRAMEDELAYMAX` ceiling to 604 us so 18-byte encrypted MIFARE Classic reads do not time out locally.

## [v1.14.77][2026-12-09] · firmware v2.4.46-cl
### Summary
 - ChameLab: **Routine maintenance** - internal UI and resource refinements

### Details
 - ChameLab: streamline internal UI resource handling.

## [v1.14.76][2026-12-09] · firmware v2.4.46-cl
### Summary
 - ChameLab: **Routine maintenance** - internal code and resource cleanup

### Details
 - ChameLab: streamline internal naming and resource handling.

## [v1.14.75][2026-12-08] · firmware v2.4.45-cl
### Summary
 - ChameLab: **Device backup and restore** - export/import all slots and settings, automatic backup around firmware updates, and direct slot-addressed HF/LF access
 - ChameLab: **MIFARE recovery and Classic enrollment** - incremental nonce-key recovery with per-sector results and a guided card initialization and key-writing wizard
 - Firmware v2.4.45-cl & ChameLab: **Compatible and editable slot data** - stock-compatible MF1 static nonce storage, a live battery indicator, and sector key/access-bit editing

### Details
 - ChameLab: replace the static green connection dot in the top bar with a live color-coded battery indicator - showing the percentage and a top charge bar beside the device summary in wide mode, and a compact circular gauge with percentage when the bar narrows.
 - ChameLab: add separate fixed-width fields below the MIFARE Classic memory dump to view and edit the selected sector's Key A, access bits, and Key B (wrapping cleanly on phones and narrow panes), make the sector Clear button collapse to an icon when space is tight, and round up odd-nibble hex field byte counters instead of showing half-bytes.
 - Firmware v2.4.45-cl: store the per-slot MF1 static nonce after the active memory blocks instead of inside the config header, keeping the dump layout compatible when switching back to stock firmware and migrating shifted slots on load.
 - ChameLab: ignore unsupported PRNG and static nonce settings when loading cards or editing slots on stock and older firmware, and hide the unsupported controls in the slot editor.
 - ChameLab: keep MIFARE nonce-key recovery running as new captures arrive instead of restarting it, skip previously attempted pairs, display each recovered key immediately, and make cancellation stop the underlying computation.
 - ChameLab: add a **Classic key enrollment** wizard in Tools (shown in the Russian UI) to initialize a slot with an existing MIFARE Classic 1K card or a random UID (including the UID copy at the start of block 1), collect nonces and candidate keys via the shared capture view, cycle through recovered key combinations with automatic RF-field tap advance, save the confirmed keys (to Known Card Keys, dictionaries, `.dic` files, or the clipboard) and the card to the library (with folder selection for new cards), and write to a blank tag using the shared MIFARE writer.
 - ChameLab: make standard text values tap-to-copy, recover captured MIFARE keys independently per card and sector with pending states and accumulated results, and add a Clear action that wipes captured data and restarts collection. Enabling MIFARE collection switches the device to emulator mode and keeps the edited slot active.
 - ChameLab: add **Export** and **Import** actions to the Chameleon page's device info section for backing up and restoring all eight slots (cards, nicknames, LED colors, emulator settings, LF card cycles) and device settings as JSON, and automatically export and locally save device data before firmware updates and import it back after flashing succeeds so flash record formats are upgraded cleanly.
 - Firmware v2.4.45-cl & ChameLab: add slot-addressed HF and LF commands (`4900-4913`, `5913-5917`) to read and write slot card data, emulator settings, Seos data/keys, HF14A-4 static APDUs, and LF IDs/cycles/frequencies without switching the active slot, and use them across backup/restore, slot swap, card loading, slot editing, and CLI `--slot` commands while keeping active-slot fallback for older/stock firmware.

## [v1.13.74][2026-12-06] · firmware v2.4.44-cl
### Summary
 - Firmware v2.4.44-cl: **Per-card LF frequency and active cycle position** - configure 100-160 kHz LF carrier frequencies per card and query the active LF card index
 - ChameLab: **Unified slot editor and live cycle marker** - manage per-card LF frequencies, duplicate LF cards, database/question match icons, and active cycle indicator
 - ChameLab: **Chameleon update UI and narrow navigation** - compact firmware update controls and open the slot list first on narrow screens

### Details
 - Firmware v2.4.44-cl: extend LF cycle storage to v6 (`lf_cycle_record`) with 100-160 kHz per-card carrier frequencies, 16 MHz PWM scaling, commands `5902-5904` (set/get/get-all slot LF frequencies), and command `5905` (`DATA_CMD_LF_GET_CYCLE_POS`) reporting `[index, count, emulating]`; add CLI commands `hw slot lffreq` and `hw slot cyclepos`.
 - ChameLab: unify HF and LF slot card lists with per-card LF carrier frequency selection (presets and custom kHz), duplicate LF card entries in a slot, marquee subtitle showing non-standard frequencies in bold, double-click editing, and an accent right-edge marker for the active cycle card updated live without changing selection.
 - ChameLab: show match state icons cleanly (green database for full match, red question mark for unknown cards), keep Add/ActionRow buttons responsive without overflow, open the slot list before a slot editor on narrow screens, and refine the Chameleon device info and firmware update section - align monospace values, replace status captions with a pulsing update arrow and target version, move actions into a single `ActionRow` (Check, Install from file, Update), and keep the firmware install confirmation dialog as plain text without release notes or SHA hashes.

## [v1.13.73][2026-12-06] · firmware v2.4.43-cl
### Summary
 - ChameLab: **Operating mode settings** - readable controls on narrow screens and clearer descriptions in all 10 languages

### Details
 - ChameLab: shorten operating mode descriptions in all 10 languages.
 - ChameLab: make the operating mode setting follow the same responsive layout as other device settings, stacking its choices when space is limited.

## [v1.13.72][2026-12-06] · firmware v2.4.43-cl
### Summary
 - ChameLab: **Automatic device settings** - save edits automatically and refine the Chameleon settings layout
 - Firmware v2.4.43-cl: **Stable slot cycling** - prevent a reset when switching slots with buttons A/B in reader mode after scanning

### Details
 - Firmware v2.4.43-cl: fix a reset when cycling slots with buttons A/B in reader mode after scanning a card.
 - ChameLab: use 14 px padding in device information and settings headers on the Chameleon page, both collapsed and expanded.
 - ChameLab: device settings save automatically after a 500 ms debounce, with pending edits applied when leaving the page. The section has an explanatory subtitle, operating mode uses the same icon/title/description row as other settings, and separators group mode, general behavior, buttons, and Bluetooth. Save/Discard buttons are removed.

## [v1.13.71][2026-12-05] · firmware v2.4.42-cl
### Summary
 - ChameLab: **Slot cards and live updates** - identify saved cards, compare slot dumps, and apply slot edits automatically without leaving the editor
 - ChameLab: **Phone navigation and exports** - return through visited screens with Back and save files through Android's system document picker
 - Firmware v2.4.42-cl: **Offline copying and device events** - fix button cloning into empty slots, restore LF emulation, and report live battery, mode, and slot changes

### Details
 - ChameLab: remember visited pages for Back navigation on phones. Closing an HF/LF scan opened from Chameleon returns to Chameleon; slot editors, slot cards, and comparisons also return to the screen that opened them, preserving unsaved-change prompts.
 - ChameLab: place slot card status icons inside card tiles, remove the tile edit shortcut, and right-align action buttons. Use a comparison icon for changed data. Choose keeps its label longest; Add uses the accent style.
 - ChameLab: prefer Android's system document save picker to prevent Xiaomi file managers from returning files without write access when exporting sniffs, dumps, and other files.
 - ChameLab: slightly brighten the blue HF and amber LF scan button backgrounds on the Chameleon and Add card pages.
 - ChameLab: identify slot cards by full dump hash, then UID/type/sector-key hash, then UID/type. Show match status and offer editing, saving a copy, updating the saved card, and comparing the slot dump without saving it. Slot actions use short labels, collapse by priority, and keep the primary label with an ellipsis when space is limited.
 - ChameLab: replace typographic dashes with ASCII hyphens across UI translations, CLI messages, website text, documentation, and source comments.
 - ChameLab: slot edits apply automatically after a 300 ms debounce, without Save/Discard controls or a leave confirmation. Immutable write snapshots preserve edits made during transfers, navigation flushes pending updates, and slot transactions serialize with device-state reads and console commands. Background saves and live refreshes keep the editor in place without flashing the activity bar or disabling its fields.
 - Firmware v2.4.41-cl: button cloning works with empty HF/LF sides, discovers the LF protocol or HF UID emulator type, enables the copied side, saves it as "Cloned", and starts emulation even from reader mode. HF copies enable MIFARE nonce / Ultralight-NTAG password capture automatically.
 - Firmware v2.4.40-cl: add opt-in USB/BLE events for battery, mode, active slot, and slot changes, with RAM revision counters for button cloning and reader/host writes.
 - ChameLab: update connected-device status and slot contents from live events, preserve unsaved editor changes, recover missed events, and avoid switching slots during background capture polling. Add `hw state` diagnostics.
 - Firmware v2.4.39-cl: fix button UID copying while preserving the configured slot types: allow long presses when the short press is disabled, support PAC/IDTECK/Pyramid slots, use the copied HF UID instead of the old MIFARE block 0, save HF changes immediately (including shadow mode), restore LF playback after reader mode, and show one combined HF/LF result. Name copied cards "Cloned".

## [v1.13.70][2026-12-05] · firmware v2.4.38-cl
### Summary
 - ChameLab: **Chameleon dashboard** - compact battery status, quick HF/LF scanning, hold-to-edit slots, and collapsible device settings
 - ChameLab: **Setup and connection** - choose the installation folder and desktop shortcut, with stable device ordering
 - Firmware v2.4.38-cl: **Accurate battery readings** - calibrated ADC and fresh measurements on request

### Details
 - ChameLab: simplify the Chameleon page with a compact circular battery gauge, rounded square slot badges (slightly taller on narrow screens) with hold-to-edit, immediate HF/LF and continuous scanning, and compact collapsible device information and settings; replace all-caps interface headings with normal capitalization across the app and website.
 - ChameLab: sort detected devices alphabetically on the Connect screen so the list order stays stable across rescans.
 - Firmware v2.4.38-cl: calibrate SAADC on startup, use a 40 µs acquisition time for the high-impedance battery divider, discard the first settling sample and average 8 samples, measure fresh battery readings on every `1025`/`1043` request (and after boot/LF reader exit) with re-entrancy protection, so initial readings on connect are accurate without waiting for the 5-second timer.
 - ChameLab: also perform a single background battery refresh ~5.2 s after opening the Chameleon page when the initial reading is non-zero, so older firmware or USB charging ramp-up updates automatically.
 - ChameLab: Fresh Windows installations have a separate page to choose the installation folder and desktop shortcut; updates keep these options automatically. Uninstall preserves unrelated files in the chosen folder.

## [v1.12.69][2026-12-04] · firmware v2.4.37-cl
### Summary
 - ChameLab: **Desktop installers and auto-updates** - one Windows EXE to run or install, themed setup, custom uninstall and desktop shortcuts
 - ChameLab: **RFID tools** - full Electra cloning to EM4305, password controls and Crypto1 decryption in HF sniffing
 - Firmware v2.4.37-cl: **Copying and reader fixes** - fix offline-copy resets and restore protected/Fudan reader compatibility

### Details
 - ChameLab: ship one universal Windows EXE that runs without installation or installs/updates ChameLab, plus macOS DMG/PKG and Linux RUN/DEB/RPM. The fixed-window Welcome → Installing → Ready wizard includes three gradient background lights that drift and smoothly change size, the animated logo, app/firmware versions, a brief project introduction, community links (including Google Play) and inline Boosty/Patreon links, follows installed language preferences or the system language, and shows Ready once per version in portable mode. Installed copies download verified updates and run the native installer automatically, preserving user data; Windows registers uninstall commands.
 - ChameLab: consolidate setup state in installation.json, add a custom uninstall wizard that asks whether to remove personal data, and identify m0n5ter as the developer in desktop package and file metadata.
 - ChameLab: always create the Windows desktop shortcut during installation and remove it during uninstall.
 - ChameLab: clone full Electra frames to EM4305, add dictionary password checks and keep/set/copy/clear controls in the LF writer and console; firmware v2.4.36-cl verifies LOGIN/write acknowledgements, supports factory Bi-phase tags and zero passwords, and preserves protection by default (issue #7).
 - ChameLab: decrypt Crypto1 MIFARE Classic commands, nested authentications, 4-bit ACK/NAK replies, and block/value payloads in HF sniffing (GUI and CLI `hf 14a sniff` / `info` / `auth-trace`) using recovered mfkey64/mfkey32 keys, known UID/card keys, dictionaries, and default keys while keeping raw trace bytes intact.
 - ChameLab: fix missing card and dictionary tiles in the web app caused by unused SQLite query parameters.
 - Firmware v2.4.36-cl: restore protected/Fudan 7-bit HALT (`50`) probe handling in MIFARE Classic emulation while preserving `HALTED` silence, so protected intercoms do not flag the emulator during polling and nonce collection.
 - Firmware v2.4.37-cl: fix a reset on long button A presses (offline card copying) caused by restarting LF emulation while the reader still owns PWM0; restore emulation only after both scans and reader shutdown.

## [v1.11.68][2026-12-03] · firmware v2.4.35-cl
### Summary
 - ChameLab: **SQLite library storage & virtualized lists** - store cards, dictionaries, folders, and known keys in SQLite (`library.sqlite3` / OPFS) with JSON migration and virtualized tile grids
 - ChameLab: **Auto-connect & UI fixes** - remember a USB/BLE device for single-device auto-connect, fix `HexBox` caret deletion across separators, and polish startup indicators
 - Firmware v2.4.35-cl: **MF3.2 emulation alignment** - align MIFARE Classic response delays, wire parity checks, and state/error handling with genuine MF3.2 tags

### Details
 - ChameLab: store saved cards, key dictionaries, folders, known card keys, and sync journal in SQLite (`library.sqlite3` on Desktop/Android/iOS/CLI and OPFS in the browser) with automatic streaming migration from legacy JSON and paged on-demand loading for large libraries.
 - ChameLab: virtualize card and dictionary tile grids (`VirtualizingTileGrid` and `BulkObservableCollection`) for responsive scrolling on large libraries, load full folder summaries without pagination, fix nested `ScrollViewer` viewport sizing and T55xx key count refresh races, and polish the startup status toast with an informational pill and ring spinner.
 - ChameLab: added an option on the Connect page to remember a USB port or BLE device and connect to it automatically when it is the only saved device visible (staying paused after manual disconnect until the user connects again).
 - ChameLab: keep the caret at the end of the remaining byte when deleting across a byte separator in hex fields (`HexBox`), make null-conditional bindings in `DictionariesView` explicit (`TargetNullValue=False`, null-conditional `Form?.Keys`), and remove the hover tooltip from `SectorKeyGrid`.
 - ChameLab: added a Google Play store link on the website home and download pages.
 - Firmware v2.4.35-cl: aligned MIFARE Classic emulation with genuine MF3.2 timing and state-machine behavior (hardware-measured AUTH, value-op, WRITE, and TRANSFER response delays with extended `FRAMEDELAYMAX`, odd-parity verification on 14A and Crypto1-encrypted frames including reader nonces without breaking detection nonce logging, overflow `RX_FRAMEEND` and standalone `RXERROR` resets, READY/ACTIVE/field-loss reset alignment, NACK `0x05`/`0x01` and value-buffer validation, and restored standard HALTED/RATS handling without Fudan probe states).

## [v1.10.67][2026-12-01] · firmware v2.4.33-cl
### Summary
 - ChameLab: **Startup library loading & diagnostic log** - load cards and dictionaries in the background at startup before enabling search or sync, and export a local diagnostic log in Settings (with process exit reasons on Android 11+)

### Details
 - ChameLab: load the library during startup and wait for cards and dictionaries before enabling search or device sync.
 - ChameLab: added a local diagnostic log with text export in Settings on every app platform. Android 11 and later also report recent process exit reasons.

## [v1.10.66][2026-12-01] · firmware v2.4.33-cl
### Summary
 - ChameLab: **LF Sniffing Studio** - 32K-sample LF capture with demodulation, overlaid waveform lab, Electra/EM410x auto-probe, and Firmware v2.4.32-cl bounded ADC capture
 - ChameLab: **HF sniffing UI & MIFARE tools** - interactive HF timeline with direction icons and cursor, aligned frame columns with Recover all progress, and MCT-style access conditions override
 - Firmware v2.4.31-cl & Sync: **Fudan probes & 3-device sync** - Fudan reader-probe handling and streaming Crypto1 RX/TX, plus 3-device sync admission and offline room recovery

### Details
 - ChameLab: refined the HF sniffing UI with an interactive timeline (direction icons and a single ringed cursor marker), split frame time and gap into aligned wide/narrow columns with direction icons, regular font sizes, softer row backgrounds, and Recover all progress; kept physical cell boundaries when inverting Manchester bits in the LF lab.
 - ChameLab: added an MCT-style option to override access conditions (trailer bytes 6-8) for every known MIFARE Classic sector while writing a dump, preserving keys and GPB and validating the encoding before writing.
 - ChameLab: removed copy buttons from LF result cards, tightened scrollbar gutters in Results/Bits/Samples, expanded error labels, and added a Reset icon.
 - ChameLab: LF waveform starts at 10 pixels per bit and caps zoom at 10 pixels per sample, offers a field-gap toggle, and follows caret navigation in decoded bits and both hex editors; result cards use two marquee lines, reserve a scrollbar gutter, and support mobile copying. The processed signal stays green, the cursor is red, and Show frame centers it at 80% of the plot width and scrolls the waveform into view.
 - ChameLab: reorganized the LF lab around a full-width waveform, a compact settings sidebar and tabbed results, decoded bits and raw samples; auto-probe highlights the active preset and the layout adapts to narrow windows.
 - ChameLab: LF analysis uses the full window width and one waveform with switchable layers, starts at one pixel per sample, and keeps the page position when applying presets, resetting filters or reconstructing repeats; auto-probe tiles show both lines in full.
 - ChameLab: LF auto-probe now prefers confirmed Electra extensions over additional compatible EM410x base frames and can confirm identical extended frames across a damaged repeat.
 - ChameLab: added a 32K-sample LF analysis lab with asynchronous demodulation, verified frame repeats, unknown-bit markers, overlaid signal and bit annotations, range analysis, repeat reconstruction, portable analysis sessions, and saving confirmed cards to the library.
 - Firmware v2.4.32-cl: added bounded, continuity-checked LF ADC capture and snapshot IDs for safe chunked downloads; shared PAC captures invalidate older LF snapshots.
 - Firmware v2.4.31-cl: ported u_n_k's Fudan reader-probe handling (7-bit HALT, REQA/WUPA, silent probe SELECT and unsupported-command responses), streaming Crypto1 RX/TX, and Gen1A state fixes to improve MIFARE Classic emulation and reader nonce capture.

 - ChameLab: fixed three-device sync when a second device invites a third while the first is offline; returning devices now establish direct sessions after membership catch-up, and interrupted invitations or device removal no longer strand offline members in a former relay room.
 - ChameLab: tagged releases now publish to Google Play production; successful pushes to any branch publish development builds to the closed alpha test, with unique Android build numbers across branches.

## [v1.9.65][2026-11-29] · firmware v2.4.30-cl
### Summary
 - ChameLab: **MIFARE tools & unified dialogs** - probe card capacity/PRNG/backdoor, edit slot nonces, and use a modal `mfkey32` wizard with consistent action headers and buttons
 - Firmware v2.4.30-cl: **Static nonces & reliability fixes** - store a custom 32-bit static nonce per slot, cap nonce logs at 1000 records, and fix reader-mode slot-save reboots
 - ChameLab: **BLE discovery & scan fixes** - filter BLE to Chameleon devices, add timeout stage diagnostics, and fix missed HF scan feedback

### Details
 - ChameLab: unified dialog headers with action icons and separators, single-line prioritized action rows, accent outlines for default buttons, and red destructive actions; made mfkey32 slot targets compact and bounded the wizard by the viewport so all eight slots fit; the wizard uses shared typography, and capture counts now update after their per-block rows.
 - ChameLab: fixed missed-scan sound and vibration not playing when an HF scan (or Ultralight dump pre-check) finds no tag.
 - ChameLab: "Skip sector" during MIFARE key search and recovery attacks now moves the sector to the end of the queue instead of permanently skipping it (disabling the button on the last sector in the queue), and Auto and manual recovery attacks now honor the selected start sector and random sector order.
 - ChameLab: mobile Bluetooth discovery now requires a Chameleon device name instead of accepting the generic Nordic UART service, preventing unrelated BLE devices from appearing in the connection list.
 - ChameLab: Bluetooth connection timeouts now include a diagnostic stage code to distinguish connection, UART service discovery, RX/TX characteristic discovery, and notification setup failures.
 - Firmware v2.4.30-cl: fixed a device reboot when saving slots in reader mode (including clearing HF after closing `mfkey32` with an LF card still present); changing a slot's enable flag now leaves emulator hardware stopped until tag mode is entered.
 - ChameLab: replaced the inline `mfkey32` card flow with a fixed-height modal wizard dialog (auto-selecting a matching slot or prompting from all 8 slots, live nonce collection with framed auth count and per-block status, key computation, waiting for the original card on the reader, and automatic dictionary-free `Auto` recovery upon detection; closable at any step with device state restoration)
 - Firmware v2.4.29-cl: fixed MIFARE Classic nonce collection writing past its buffer after 1000 records; further records are discarded while emulation continues.
 - ChameLab: slot loading now uses the saved card’s PRNG and static nonce; added a static nonce editor in emulator settings and `hw slot prng --nonce`. Firmware v2.4.28-cl stores an arbitrary 32-bit nonce per slot, preserves existing dumps during migration, and uses it for both first and nested authentication.
 - ChameLab: card scanning now probes MIFARE Classic capacity instead of relying on SAK, and shows detected capacity, PRNG type, the static nonce, and confirmed backdoor detection in three blocks in one row sized by their content, prioritizing expanded capacity details, showing bytes and localized PRNG names (or the static nonce) in the compact view and automatically expanding values into details when they fit; inspection results are saved with the card and included in JSON export and device sync

## [v1.9.64][2026-11-27] · firmware v2.4.27-cl
### Summary
 - ChameLab: **Single-file Desktop & CLI builds** - NativeAOT builds on Windows, Linux, and macOS now bundle native graphics libraries in one executable with automatic first-run self-extraction (lazy for CLI)
 - ChameLab: **Fixed NativeAOT language switching** - all translated UI resource assemblies are embedded into the native binary so switching languages works in release builds

### Details
 - ChameLab: desktop (`ChameLab`) and CLI (`chamelab`) NativeAOT builds on Windows, Linux, and macOS (`osx-arm64`, `osx-x64`) now ship as single executables by compressing native libraries (`av_libglesv2`, `libSkiaSharp`, `libHarfBuzzSharp`, `libAvaloniaNative`) into the binary and extracting them on demand into a hash-versioned local cache (in CLI, only when opening `--plot-capture`), and strip debug symbols from CLI release archives
 - ChameLab: fixed UI language switching in NativeAOT builds by collecting `ReferenceSatellitePaths` from `ProjectReference` targets (embedding all `ChameLab.Core.resources.dll` translations directly into the native binary)

## [v1.9.63][2026-11-27] · firmware v2.4.27-cl
### Summary
 - ChameLab: **.NET 11 & NativeAOT** - Desktop, CLI, and Relay now compile natively for faster startup and smaller self-contained builds (iOS now requires iOS 15.0+)
 - ChameLab: **Gen4 Ultimate config & multi-key mfkey32** - experimental GTU magic card configuration in Tools, plus recovering all distinct reader keys per block in mfkey32
 - ChameLab: **Mobile Console selection & MIFARE UX** - touch text selection handles in Tools → Console, smarter MIFARE key search defaults, and empty-dictionary hints

### Details
 - ChameLab: migrated all .NET projects, packages, and CI to `.NET 11` (`Avalonia 12.2.0`), enabled NativeAOT (`PublishAot`) for Desktop, CLI (`chamelab`), Tools, and Relay, raised the minimum iOS version to `15.0`, and declared `UIApplicationSceneManifest` for the iOS 27 SDK
 - ChameLab: added experimental Gen4 Ultimate (GTU) magic card configuration tool in Tools (read/write 30-byte configuration, permanent lock, UID write preserving manufacturer/lock bytes, memory-backed settings for OTP/NTAG password/PACK/version/signature, and raw block read/write; untested on physical Gen4 hardware)
 - ChameLab: `mfkey32` now recovers all distinct reader keys for the same block and key type in nonce collection, the recovery wizard, and CLI instead of stopping at the first key
 - ChameLab: added mobile touch text selection in Tools → Console (long press a token to select, drag to extend or adjust drop handles, and use the floating Copy / Select all bar without stealing focus or breaking scroll)
 - ChameLab: the dictionary picker now suggests creating or downloading a dictionary when none are available, and highlighted the Add card and Add dictionary buttons in the left menu with the accent color
 - ChameLab: MIFARE key search now defaults to batches within one sector, starting from the selected sector, with remaining sectors in random order; startup migrates the old default combination once and preserves custom choices

## [v1.8.62][2026-11-26] · firmware v2.4.27-cl
### Summary
 - ChameLab: **Backup conflict resolution & AltStore feeds** - choose Skip, Overwrite, or Keep both per item when importing a backup, and add AltStore / SideStore update feeds on the website
 - ChameLab: **Content-based slot matching & folder UX** - match slot cards by SHA-256 content hash, assign unique `(n)` names across imports/duplicates, and cap folder nesting indent
 - ChameLab: **Safer T55xx clear, modal danger dialogs & marquee notices** - clear T55xx password protection cleanly, use aligned modal dialogs on Chameleon, and scroll long success notices

### Details
 - ChameLab: added a backup import conflict resolution dialog letting you pick Skip (`A`), Overwrite (`B`), or Keep both (`AB`) per conflicting card or dictionary (or for all at once)
 - ChameLab: publish stable (`altstore.json`) and development (`altstore-dev.json`) AltStore / SideStore update source feeds on the website with one-tap add buttons on the download page
 - ChameLab: match active slot cards by full content using a SHA-256 hash index and save unmatched cards to the last selected folder; assign unique incremented `(n)` names across cards, dictionaries, duplicates, scans, sync, backups, and imports; preserve active vs inactive folder highlights, fix folder label clipping/line spacing/action fade, import files into the current folder, and cap total folder nesting indent at 60 px
 - ChameLab: T55xx "Clear" password option now removes password protection so the tag becomes unprotected (the default key `20206666` remains available under "Set" when left empty)
 - ChameLab: fixed Clear BLE bonds, Reset settings, and Factory reset on the Chameleon page, replaced their flyout popups with standard modal confirmation dialogs, aligned the danger buttons with the settings fields above (shrinking to fit text and collapsing to icons on narrow screens), and clarified the factory reset descriptions
 - ChameLab: long success toast notices now scroll in a marquee inside the toast bounds instead of overflowing on a single line

## [v1.8.61][2026-11-25] · firmware v2.4.27-cl
### Summary
 - ChameLab: **Slot active toggle & unified slot badges** - enable or disable slots with cards in the slot editor, skip inactive slots when stepping, dim inactive slots, and show split-color circular slot badges across all pages
 - ChameLab: **Cleaner BLE battery firmware updates** - harden final DFU execute writes and prompt to wake the device with button B twice when needed
 - Firmware v2.4.27-cl: **Consistent slot enable handling** - keep the active slot unchanged when toggling another slot and immediately stop/update emulation on the active slot

### Details
 - ChameLab: added a "Slot active" switch in the slot editor header (automatically enabled when adding a card to an empty slot, disabled when all cards are removed, and guarded against deactivating the last active slot); inactive slots are dimmed in the slot lists and skipped by prev/next stepping on the Chameleon page while remaining selectable by direct tap
 - ChameLab: unified the circular split-color `SlotBadge` control across Chameleon, Slots (list and editor header), and Cards (slot assignment and MFKEY32 slot picker), and updated the slot editor header card to a compact one-line-per-frequency layout
 - ChameLab: handle BLE firmware updates on battery cleanly - harden final DFU execute writes against immediate bootloader disconnect, prompt to press button B twice to wake the device (the Chameleon bootloader enters System OFF on battery both after DFU and after firmware activation), and report the update as installed rather than failed if reconnect times out
 - Firmware v2.4.27-cl: `cmd_processor_set_slot_enable` now switches away only when disabling the currently active slot (leaving it selected if no other slot is active) and updates `tag_emulation_sense_switch` and the slot LED immediately; slot cycling checks that an enabled frequency has a valid card type

## [v1.8.60][2026-11-24] · firmware v2.4.26-cl
### Summary
 - ChameLab: **Reliable Bluetooth connections** on Android, iOS, and Web - fixes hangs with BLE step timeouts and post-GATT MTU negotiation
 - Firmware v2.4.26-cl: **Accurate battery level on wake** - measures voltage on boot instead of reporting 0% over BLE (with an app fallback for older firmware)
 - ChameLab: MIFARE Classic write mode is now always visible in slot settings, plus cleaner sync button and dialog layout

### Details
 - Firmware v2.4.26-cl: measure battery voltage immediately on boot (and on demand if still zero) instead of waiting for the first 5-second timer tick, fixing 0% battery readings right after waking the device over BLE
 - ChameLab: automatically re-read battery level in the background when a freshly woken device initially reports 0 mV (for older firmware)
 - ChameLab: fixed BLE connection hangs on Android/iOS/Web by moving MTU negotiation after GATT setup with a short timeout, adding timeouts across all BLE connect/cleanup steps, connecting directly via the discovered device handle, and keeping BLE connect on the UI thread
 - ChameLab: moved the MIFARE Classic write mode selector out of the nonce collection section in slot settings so it is always available
 - ChameLab: sync start/join buttons now use `ActionRow` (emphasizing Join on mobile and web, Start on desktop) and sync pairing dialogs left-align their text

## [v1.8.59][2026-11-24] · firmware v2.4.25-cl
### Summary
 - ChameLab: **Reliable device pairing** cleans up canceled group joins; update both devices for completion confirmation
 - ChameLab: clearer group actions, a join dialog, and matching verification dialogs with smaller codes
 - ChameLab: uppercase monospace connection codes, clipboard buttons, QR copying, and stable loading placeholders

### Details
 - Firmware v2.4.25-cl: initialized the reserved bytes in the ioProx ADC host-test expectation, fixing nondeterministic CI failures; card-reading behavior is unchanged
 - ChameLab: canceled or interrupted group joins no longer leave a phantom member when both devices support completion confirmation; pairing dialogs use matching alignment and smaller verification codes in the regular font
 - ChameLab: leave a sync group from the delete button on this device's card, keeping the exit confirmation; reduced Settings separator spacing
 - ChameLab: clearer sync group actions, a join dialog with large verification codes, uppercase monospace connection codes, and clipboard buttons and QR copying; desktop emphasizes creating a group, while mobile emphasizes joining; invitation code placeholders reserve space for the code and copy button to keep the dialog steady
 - ChameLab: fixed relay connections timing out while waiting to approve device sync pairing or card sharing

## [v1.8.57][2026-11-24] · firmware v2.4.24-cl
### Summary
 - ChameLab: **Device sync** keeps saved cards, folders and key dictionaries in sync across all your devices without an account, with end-to-end encryption, card history, and direct card sharing
 - Firmware v2.4.24-cl: IDTECK PSK1 reading, reliable PAC and LF reads over USB and Bluetooth, and fixed HF tag emulation timing
 - ChameLab: reliable iOS Bluetooth firmware updates, single-instance desktop background sync in the tray, and redesigned Settings

### Details
 - ChameLab: fixed iOS and trimmed browser builds of device sync
 - Firmware v2.4.24-cl: fixed LF host test compilation with newer GCC versions
 - ChameLab: **Device sync** (Settings → Device sync) keeps the saved cards, their folders and the key dictionaries the same on all of a user's devices, without an account. The data and its history stay only on the devices: the relays just bring devices together while they are online and pass on what they cannot read (Noise XX, end to end), and devices on the same network sync directly, without the internet. **Start sync** on one device, then **Add device** shows a QR code (no digits to compare, and it works without the internet) and a code to type (both screens then show six digits to compare). Edits merge per field, concurrent edits of one dump keep both versions (the second as a "(conflict)" copy), a deleted card can be restored, device cards show platform and connection status, and the current device can be renamed inline
 - ChameLab: the desktop app enforces a single instance (bringing the existing window to the front), can keep syncing in the background from a tray icon with a first-time notification when closed, and can start with the system so a phone opened later finds a device that has everything; `chamelab sync serve` runs the same node without a UI (Docker recipe in `ChameLab.Cli/deploy`)
 - ChameLab: **Export → Send to another device** sends a card to any ChameLab, including someone else's, by QR code or code; it arrives through **Receive from a device** on the Add a card page (or by scanning the QR code there). **Export → History** lists the card's earlier versions from all devices and restores any of them
 - Relay: `/room/{id}` for sync rooms (the relays need redeploying before sync works over the internet)
 - ChameLab: fixed Bluetooth firmware updates on iOS (MTU payload alignment, DFU service UUID handling, and keeping the device awake during transfer)
 - ChameLab: redesigned Settings with grouped preferences, moved the theme picker from the app bar into Settings, and pinned the website and community links bar; the left navigation pane keeps only Cards and Dictionaries scrollable; device scanning and connecting run off the UI thread so the interface stays responsive; improved continuous scan icons
 - Firmware v2.4.24-cl / CLI: read IDTECK PSK1 cards with two-frame confirmation, including LF auto detection, T5577 write verification, and `lf idteck read` in the CLI
 - Firmware v2.4.24-cl: reliable PAC reading over USB and Bluetooth - resets tag power before repeated reads, captures three complete frame periods in one contiguous EasyDMA buffer (avoiding sample gaps when BLE delays streaming ADC interrupts), combines the periods with a coherent median filter to reject nonrepeating interference, filters short LC ringing, retains fractional symbol time across 32 clock phases with parallel clipped and full-range NRZ hysteresis decoders, and gives PAC the same 500 ms acquisition budget in LF auto detection as a direct scan
 - Firmware v2.4.24-cl / CLI: negative ADC samples no longer wrap into large spikes in Pyramid, HID Prox and ioProx readers or LF captures, preventing missed reads and failed T5577 write verification near the antenna; improved EM410x/Electra DMA decoding and slot switching, LPCOMP state tracking, burst frame sizing, and SAADC circular buffer teardown; `lf em410x econfig` in the CLI handles 13-byte Electra IDs
 - Firmware v2.4.24-cl: fixed HF tag emulation ISO14443-A FDT timing (skips System ON sleep while emulating, holds the 64 MHz HFXO clock across HF field presence, and raises NFCT IRQ priority), improved NFCT recovery on field loss or incomplete transmissions, prevented changing an inactive slot type from overwriting the active slot RAM buffer, and added nested capture timing retries with TIMER2 IRQ recovery in `mf1_toolbox`

## [v1.7.56][2026-11-22] · firmware v2.3.22-cl
### Summary
 - Firmware v2.3.22-cl: Electra cards read reliably over Bluetooth with their full 13-byte identifier
 - Firmware v2.3.22-cl: buttons A and B are debounced independently, so pressing them close together no longer loses a button event
 - ChameLab: the iOS build has the app icon and a branded launch screen

### Details
 - Firmware v2.3.22-cl: Electra cards no longer intermittently appear as ordinary 5-byte EM410x cards over Bluetooth. Hardware edge timestamps and a DMA capture fallback recover the full signal despite interrupt delays and comparator noise; matching complete frames confirm all 13 identifier bytes before accepting an Electra read. Difficult reads can take longer while the identifier is confirmed. Tested with 300 consecutive Bluetooth reads of the same card, with identical full identifiers
 - Firmware v2.3.22-cl: buttons A and B have separate debounce timers and event storage, so one button no longer overwrites the other's pending press
 - ChameLab: the iOS build includes the app icon at the required sizes and shows the ChameLab artwork on its launch screen

## [v1.7.55][2026-11-22] · firmware v2.3.21-cl
### Summary
 - ChameLab: continuous HF and LF scanning collects every card found, without duplicates; a repeated card is highlighted, and a tap opens it for editing
 - ChameLab: every release includes an unsigned iOS build for installation with AltStore, SideStore or Sideloadly
 - ChameLab: app and firmware update checks use the website instead of the rate-limited GitHub API

### Details
 - ChameLab: **Scan HF** and **Scan LF** have a continuous scan button that collects every card found. Each card is added only once, finding it again highlights it, and saved cards appear under their saved names; tapping a card stops the scan and opens it for editing
 - ChameLab: an unsigned iOS build, `chamelab-<version>-ios.ipa`, comes with every release and is on the download page. It installs on an iPhone or iPad with AltStore, SideStore or Sideloadly, which sign it with your Apple ID (a free Apple ID keeps it working for 7 days, then it is signed again)
 - ChameLab: app and firmware update checks read the release manifest on the website instead of the rate-limited GitHub API, so they no longer stop working when a shared mobile or office address exhausts the API limit; GitHub remains the fallback if the website cannot be reached
 - ChameLab: the byte count at the right of a hex field is no longer clipped by the text box's inner content area

## [v1.7.54][2026-11-20] · firmware v2.3.21-cl
### Summary
 - ChameLab: **Compare dumps** moves to Tools: pick card A and card B from the saved cards or dump files and see both dumps in one hex view, the differing bytes highlighted
 - ChameLab: the card page has one **Export** menu: Duplicate, QR code, Copy to clipboard and the JSON, .bin and .eml files. The copied link adds the card on another device with the new **Paste link** tile
 - ChameLab: choosing a saved card (for a slot or a comparison) lists the cards by folder, with a search that matches names, UIDs and folders

### Details
 - ChameLab: **Compare dumps** is a tile in Tools instead of an action on the card page. **Card A** and **Card B** are each chosen from the saved cards with a MIFARE Classic or Ultralight / NTAG dump, or from a dump file; once one side is chosen, the other offers only cards with the same kind of memory, and **Clear** starts over. Both dumps are shown in one read-only hex view, each block (page) as a row of card A over a row of card B, MIFARE Classic sectors under their headings, the differing bytes in the accent color
 - ChameLab: a shared card picker: a search line over a compact list of the saved cards (color, name, type and UID), cards in folders under folder headings. A search for a folder's name lists the whole folder. Used by **Choose a saved card** on the slot page and by Compare dumps; the picker dialogs take the full height, so they don't shrink and grow while the search filters the list
 - ChameLab: on the card page, **Duplicate**, **Export** and **QR code** are one **Export** menu: Duplicate, QR code, Copy to clipboard, then JSON file, .bin dump and .eml dump. **Copy to clipboard** copies one link that carries the whole card (also one too big for a single QR code); opened in a browser, it loads the card into the web app
 - ChameLab: **Paste link** on the Add a card page opens a card link from the clipboard for review, like a scanned QR code, in every version of the app
 - ChameLab: the QR code and **Assign to slot** open as dialogs over the dimmed card instead of a panel under its header; a click on the QR code closes it, as do the close button and Esc
 - ChameLab: on Android, saved files no longer get their extension twice (“t55xx-key.dic.dic”)
 - ChameLab: the navigation pane no longer flashes open when the app starts in a narrow window

## [v1.7.53][2026-11-18] · firmware v2.3.21-cl
### Summary
 - ChameLab: the slot page shows the MIFARE Classic nonces and Ultralight / NTAG passwords the emulator collects as they come in, recovers the MIFARE keys from the nonces itself and saves them to a dictionary or a file
 - ChameLab: mfkey32 starts even when the card isn't in a slot yet and offers to load it into one
 - Web app: the browser's Back closes dialogs and goes back a page instead of leaving the site; on iPhone, downloads work and Safari no longer zooms in on text fields

### Details
 - ChameLab: on Android, a card scanned from a QR code is laid out at the full width again: the v1.7.52 fix didn't take, and the action buttons (also above the memory and in the save bar) still piled up while the tag type and UID fields stayed blank. Whatever changes while the scanner or a file picker covers the app is now laid out again once the app is back in front
 - ChameLab: the MIFARE Classic and Ultralight / NTAG emulator settings of a slot fold away under their headers. MIFARE Classic has a **Collect nonces** switch, Ultralight / NTAG its **Password detection**; while one is on, the slot page shows how many nonces or passwords the emulator has collected, read again every second while the page is open. Keys are recovered from the MIFARE nonces with mfkey32 as they come in and listed with the card's UID, sector and key type; captured Ultralight passwords are listed as they are. **Save keys** copies them to the clipboard, adds them to a dictionary or a new one, or saves a .dic file. Saving the slot no longer clears what was collected unless the switch itself changed
 - ChameLab: mfkey32 can be started for a card that isn't in a slot yet: it asks to load the card into a slot, lists the slots, and goes on once the card is loaded into the one picked
 - ChameLab: downloaded key dictionaries are named after their row in Download, with the project's short name in front (“PM3 - MIFARE Classic”, “FZ - …”, “FZU - …”); the Downloaded from caption under the name is gone
 - ChameLab: Discard and Save in the save bars of a new or edited card drop their labels and keep only icons when short of room (Discard first), instead of running past the edge
 - ChameLab: editing a card's UID no longer scrolls the page down to the sector grid
 - Web app: the browser's Back button closes the open dialog or goes back a page; in Chrome and Safari the first Back used to leave the site at once
 - Web app: in Safari on iPhone, key dictionary downloads and update checks work; they failed with “Load failed”
 - Web app: Safari on iPhone no longer zooms in when a text field gets focus, which left the app cut off on the right and at the top

## [v1.7.52][2026-11-17] · firmware v2.3.21-cl
### Summary
 - ChameLab: card folders nest, and key dictionaries can be filed in folders too
 - ChameLab: **Add dictionary** offers Import file, Enter manually or Download of the Proxmark3 and Flipper key dictionaries
 - Firmware v2.3.21-cl: **Scan LF** finds the tag type itself; Farpointe / Pyramid, HID Prox and ioProx read reliably, and Pyramid cards can be written to T5577

### Details
 - ChameLab: when the save bar appears under a page (or grows to show a save error), the field being edited scrolls back into view instead of ending up behind the bar; in the hex editors, the caret's line
 - ChameLab: on Android, the arrow keys of the on-screen keyboard's text editing panel (Gboard and others) move the caret in the hex editors, and its Select, Copy, Paste and Select all work there too
 - ChameLab: on Android, a card scanned from a QR code (or anything else that changed while the camera or a file picker was open) no longer comes back half drawn, with fields missing and the action buttons piled over each other
 - ChameLab: card folders nest. A folder can hold folders, as deep as needed: **New folder** in an open folder (or **New folder inside** on its row in the navigation pane) makes one in it, **Move** takes the open folder with everything in it into another folder or back to the top, and the back button goes up one level, to where that folder's list was scrolled. The navigation pane lists a folder's folders under it, indented, behind an arrow that shows or hides them; an open folder lists its folders as tiles after its cards, each with the number of cards in it. The folder pickers indent folders under the ones they are in. Deleting a folder moves its cards (and those of the folders in it) up to the folder that held it. Folders imported from Chameleon Ultra GUI keep their nesting, and libraries imported earlier, whose nested folders became names like “Work / Doors”, come back nested
 - ChameLab: key dictionaries can be filed in folders, nested like the card folders: the dictionary folders are listed under Dictionaries in the navigation pane, dictionaries are dragged onto a folder or moved from the **Folder** button in the editor, and a new or imported dictionary goes into the folder shown. Backups keep the folders of cards and dictionaries, empty ones too
 - ChameLab: the Dictionaries page has one **Add dictionary** button (also on its row in the navigation pane) in place of Import and New dictionary; like Add card, it offers where the dictionary comes from: **Import file**, **Enter manually** or **Download**. Download lists the key dictionaries the Proxmark3, Flipper Zero and Flipper Unleashed projects publish (MIFARE Classic, Ultralight C and AES, Plus and DESFire, iCLASS, T55xx, Hitag2) and fetches the one picked from GitHub; it opens for review before it is saved, in the folder shown. Key files with a comment after a key on its line (as Proxmark3 writes them) now import those keys too
 - ChameLab and CLI: Farpointe / Pyramid cards can be written to T5577 tags. The full 128-bit frame is kept as read, written at FSK2a, RF/50 with the configuration block last, and read back with a Pyramid scan before success is reported. It uses the raw T55xx block command, so no firmware update is needed. Write a saved Pyramid card from Saved cards, or use `lf pyramid write --raw <32 hex digits>` or `--fc <0..255> --cn <0..65535>` in the console / CLI; `lf clone --type pyramid` works too. Password recovery and the Keep / Set password choice work as for the other readable T55xx formats
 - ChameLab: the key dictionary pickers (MIFARE key recovery, T55xx passwords) list dictionaries under their folders, nested as on the Dictionaries page, and each folder has its own All and None. The picker no longer leaves a wide gap above its header, and on phones its scroll bar takes a column of its own instead of lying over the switches
 - Firmware v2.3.21-cl / ChameLab: **Scan LF** finds the tag type itself, and the **LF protocol** picker is gone: it finds EM410x (and Electra), Viking, Jablotron, HID Prox, ioProx, Farpointe / Pyramid and PAC tags and says which one it read. The new firmware command 3037 listens for each protocol in turn in one call, about a second when no tag answers; with older firmware ChameLab sends the scans one by one, half a second each. An EM410x read with a short timeout now still waits for the rest of an Electra frame instead of reporting the plain EM410x ID. In the console / CLI: `lf search`
 - Firmware v2.3.21-cl: Farpointe / Pyramid, HID Prox and ioProx tags read reliably. The FSK reader judged each bit over a window that started wherever the read began, so when that fell mid-bit every bit change came out at random and the frame failed its checks: a Pyramid test tag read 2 times in 30, and in simulation HID and ioProx missed about one start in seven even on a clean signal. The reader now takes a bit from windows at every fifth (RF/64: quarter) of a bit, with a demodulator light enough for 125k samples a second, and finds the frame in whichever lines up: the Pyramid tag reads 30 times in 30. HID Prox and ioProx also take a card only once two frames agree: with a weak signal ioProx could return a wrong ID that passed its 8-bit checksum
 - ChameLab: Add card and Add dictionary work alike. Where the new card or dictionary comes from has only a Back button at the top left, no close button; a scanned, imported, downloaded or hand-entered card or dictionary has Back there too, even beside the list, and it (or Discard) returns to that choice, or to the downloads for a downloaded dictionary, instead of an empty pane. The Back buttons of these screens stay in one place at the top instead of following the height of the text beside them

## [v1.6.51][2026-11-16] · firmware v2.3.20-cl
### Summary
 - Firmware: multi-card LF slots can switch cards on each tap or in turn while the device stays in the reader's field
 - ChameLab: on phones, the on-screen keyboard no longer covers the caret in the card memory editor
 - ChameLab: Discard in the save bars is red with an icon

### Details
 - Firmware v2.3.20-cl / ChameLab: multi-card LF slots get a **Switch cards** setting. **Each tap** (the default) sends the next card on each appearance of the reader's field, as before. **In the field** brings back sending the cards in turn while the device stays at the reader, with the time per card (1-10 bursts) and the silence between cards (0-3 s); the card being sent when the field goes away is remembered, and the next pass starts from it instead of the first card. New commands 5910-5912 set and read the mode; 5907-5909 are unchanged. Lists saved by firmware v2.3.6-cl-v2.3.7-cl and not yet re-saved come back in **In the field** with their timing
 - ChameLab: on phones, when the on-screen keyboard opens over the card memory editor, the page scrolls to the caret instead of showing the top of the editor, which could leave the caret under the keyboard; on older Android the memory editor is scrolled into view at all
 - ChameLab: the save bars on the Cards, Slots, Dictionaries and device pages drop the Unsaved changes label; Discard is red with an icon on all of them

## [v1.6.50][2026-11-16] · firmware v2.3.19-cl
### Summary
 - ChameLab: writing a MIFARE Classic card to a magic card always writes the card's UID into block 0
 - ChameLab: on Android, Enter in the hex editors keeps the on-screen keyboard open and moves to the next row
 - ChameLab: a Support us link in Settings and under the device in the navigation pane

### Details
 - ChameLab: the website and community links in Settings drop their labels and keep only icons when the row is too narrow, instead of running past the edge (the Russian UI with its four links did)
 - ChameLab: a link to the support page, in Settings and as a button under the device at the foot of the navigation pane (Support us on Patreon), with a heart in the accent color - Boosty in the Russian UI, Patreon in the others; it keeps its label longest when the links run short of room. The copies from Google Play and the App Store leave it out. The website footer, README and the GitHub Sponsor button link there too
 - ChameLab: the card editor no longer offers SEOS as a card type; loaded into a slot from the app it lacked its data and keys. SEOS emulation stays in the CLI (`hf seos eload`, `hf seos keys`)
 - ChameLab: writing a MIFARE Classic card to a magic card writes the UID shown on the card even when block 0 is empty (sector 0 cleared or never read) or holds another UID; block 0 is built from the UID, SAK and ATQA, as ChameleonUltraGUI does
 - ChameLab: on Android, the Enter key of the on-screen keyboard in hex editors keeps the keyboard open instead of hiding it: in the dictionary key list it adds a row, in card memory it moves to the start of the next row (Enter does the same on the desktop)

## [v1.6.49][2026-11-15] · firmware v2.3.19-cl
### Summary
 - ChameLab: Tools has a Console that runs the command line client's commands over the app's own connection, on the desktop, on phones and in the web app
 - CLI: `hf mf autopwn` recovers keys the way the app's Auto button does, with the same dictionary search settings
 - ChameLab: MIFARE Classic dumps of cards with a 7-byte UID import with the full UID

### Details
 - CLI: `hf mf autopwn` accepts `--method single-key|all-sectors|one-sector`, `--start-sector N` and `--sector-order sequential|random`, matching the UI's dictionary search settings. The start sector is validated against the scanned card; help and console completion include the options
 - ChameLab and CLI: automatic MIFARE Classic recovery limits each request to 8 authentication checks over USB/TCP or 32 over BLE, counting each key/sector/A-or-B combination separately. All-sectors searches retain the chosen sector order, progress marks only the current request's pairs, and Stop waits only for that bounded request while retaining its confirmed keys
 - CLI: `hf mf autopwn` uses the same automatic recovery planner as the UI's Auto button, including SEN priority, confirmed-key reuse and PRNG-based attack selection. It shows method and sector/key progress, avoids repeating the dictionary pass when reading, and saves confirmed keys and partial dumps on cancellation or failure
 - ChameLab: Tools has a Console that runs the command line client's commands over the app's own connection, with history shared with the CLI, Tab completion and a hint line of what may come next. It takes the whole height of the window, marks the commands typed, and can wrap lines and follow the newest output (both remembered). While a command runs it has the device to itself; relative file names go to Documents/ChameLab or a folder you choose (on phones they stay inside the app, in the web app until the page is reloaded), and data plot opens the samples in Sniff LF. On phones a tap on a hint adds it to the line
 - Linux udev rule: the logged-in user gets access to the Chameleon and its DFU bootloader without joining dialout (uaccess), and ModemManager leaves the bootloader port alone too; the file is now resource/driver/70-chameleon-usb-device.rules (@fooberticus)
 - ChameLab: MIFARE Classic .bin and .eml dumps of cards with a 7-byte (or 10-byte) UID import with the full UID, SAK and ATQA instead of the first 4 bytes. The UID size is read from block 0
 - ChameLab and CLI: the firmware version shows in full (v2.3.19-cl) instead of major.minor, in the header, on the device card and in `hw version`; the device card no longer repeats the git version

## [v1.5.48][2026-11-15] · firmware v2.3.19-cl
### Summary
 - ChameLab: firmware updates over USB on macOS find the device again after it restarts into its bootloader
 - ChameLab: Ultralight EV1 clones are recognized by their size, and Proxmark mfu dumps import as Ultralight / NTAG

### Details
 - ChameLab: on macOS a firmware update over USB lost the device once it restarted into its bootloader and timed out, because macOS can give the bootloader's port the same name as the application's. The bootloader is now found by its USB id
 - ChameLab: clones that answer GET_VERSION with a non-NXP product type are typed by their storage size, so a 41-page Ultralight EV1 clone no longer reads as NTAG213; the end of an unknown model's memory is found page by page instead of keeping wrapped copies of page 0
 - ChameLab: Proxmark mfu JSON dumps import as Ultralight / NTAG, with version, signature and counters, instead of MIFARE Classic

## [v1.5.47][2026-11-15] · firmware v2.3.19-cl
### Summary
 - ChameLab: two dumps can be compared, against another saved card or a dump file, with the differing bytes highlighted

### Details
 - ChameLab: two dumps can be compared. Compare on an open MIFARE Classic or Ultralight / NTAG card lists the blocks (pages) that differ from another saved card or a dump file, any import format, with the differing bytes highlighted and the UID, SAK, ATQA, ATS and type differences above; it follows edits of the open card as they are made, and can show every block

## [v1.5.46][2026-11-14] · firmware v2.3.19-cl
### Summary
 - ChameLab: cards can be shared as QR codes: show a card as a code (a series for big dumps) and scan it with the camera on Android, iOS and in the web app, or from a screenshot; a phone's own camera opens the card in the web app
 - ChameLab: Linux finds the Chameleon and its DFU bootloader over USB (@fooberticus)

### Details
 - ChameLab: cards can be shared as QR codes. A saved card's QR code button shows it as a link to the web app, so another phone's ordinary camera opens the card there; a card too big for one code (a MIFARE Classic 4K dump, usually) becomes a series of codes that change by themselves, with arrows and pause. Add a card → QR code reads them with the camera on Android (Google Play services' scanner), iOS and in the web app, or from a screenshot or photo on every platform; the parts of a series can come in any order, and the card opens for review before it is saved. The card data stays in the link's #fragment, which browsers never send to the server
 - ChameLab: Linux finds the Chameleon and its DFU bootloader over USB. The USB vendor ID is read from the port's sysfs uevent; the former lookup followed the /sys/class/tty links to a nonexistent path, so no USB device was ever offered (@fooberticus, #5)

## [v1.5.45][2026-11-14] · firmware v2.3.19-cl
### Summary
 - ChameLab: a Skip sector button in the MIFARE Classic recovery panels moves on from a sector that takes too long, keeping the keys already found
 - ChameLab: static nested finds keys on cards that return different nonce generations for different sectors or key types

### Details
 - ChameLab: during dictionary searches and sector attacks the read and target card recovery panels show Skip sector next to Stop. It cancels the current sector's calculation and skips its remaining key types for the rest of the run, including Auto's reuse and fallback stages; confirmed keys are kept, a firmware command already running finishes and its keys are retained, and a new run can try the sector again. The progress line is shorter: `Sector 5A · key 3 of 100`
 - ChameLab: static nested no longer derives the nonce offset from the seed key type alone. It keeps the first result when both captures agree on a key and otherwise tries the other offset pair (160/320 or 161/321), so a card that answers some sectors with one nonce generation and others with another no longer loses the correct key after Auto propagates a new seed

## [v1.5.44][2026-11-13] · firmware v2.3.19-cl
### Summary
 - ChameLab: narrow screens keep everything in view: button rows tighten their gaps and icons, and titles scale down to fit; the desktop window can be made as narrow as a phone
 - ChameLab: Google Play offers the Android app on devices without Bluetooth or location hardware too, where USB and TCP still work

### Details
 - ChameLab: Android declares Bluetooth and location hardware optional, so Google Play also offers the app on devices without them (USB and TCP still work there)
 - ChameLab: narrow screens keep everything in view: a button row too narrow even for its icons closes the gaps between buttons and inside them down to 4 px, then narrows the icons; the Connect title and an open tool's title scale down to fit, and the Connect hint wraps within the page. The desktop window can be made as narrow as a typical phone (376 px). The Russian Settings show the website, Telegram and MAX without Discord, which stays for every other language

## [v1.5.43][2026-11-13] · firmware v2.3.19-cl
### Summary
 - ChameLab: Auto reaches Nested, Static nested or Hardnested faster, using a confirmed key after a reuse check instead of first running a long ordinary-key SEN search
 - ChameLab: card inspection stays fast - scanning and the recovery panels read the PRNG and cached results instead of running Darkside to decide which attacks to offer
 - Firmware: a hidden-sector static encrypted nonce request returns the requested sector range instead of sector zero, so recovering the FM11RF08S sector needs v2.3.19-cl

### Details
 - ChameLab: Auto uses a confirmed key for Nested, Static nested or Hardnested after checking reuse, instead of starting a long ordinary-key SEN search first. SEN yields after its first successful candidate batch and resumes saved candidates if the seeded method fails; global candidate verification shows checked/total progress
 - ChameLab: scanning a card and the read and target card recovery panels inspect the PRNG and reuse cached results instead of running Darkside to decide which attacks to offer, so card inspection stays fast. A weak PRNG keeps offering Darkside until a cached result rules it out; the attack confirms the card is vulnerable only when it is selected or when Auto needs a seed after SEN, and Auto limits that seed attempt to a single target instead of probing every sector
 - ChameLab: the host waits up to 120s for a Darkside reply, since a full parity sweep or a confirmed absence of NACK can exceed the former 60s limit; a Darkside capture drains its reply before honoring Stop, so a cancelled request's late response no longer leaks into the next collection
 - ChameLab: the host skips optional hidden-sector range captures on identified firmware older than v2.3.19-cl rather than accepting a stale sector-zero reply as genuine sector-32 evidence
 - ChameLab: the card details of a new or saved card have a dice button next to the UID that fills in a random UID valid for the tag type: an HF UID keeps its length (Ultralight and NTAG get 7 bytes with the NXP manufacturer byte) and avoids cascade-tag values, and a read MIFARE Classic block 0 or Ultralight / NTAG pages 0-2 take the new UID and its check bytes (Undo restores them); a scanned card is checked against the saved cards again, and a saved card shows as changed; LF cards get a random EM410x, EM4100 Electra, Viking, Jablotron or PAC ID, or a 26-bit HID Prox / Pyramid card. ioProx and IDTECK are not offered, since their IDs carry check fields
 - ChameLab CLI: a device can be shared and joined over the relay from the command line, the same way the app does it. `hw share` opens the connected Chameleon on this computer and prints a code (`hw share -p PORT` picks a specific serial port or `tcp://host:port`); `hw connect --code TR1-ABCD-1234` joins a device someone shares from another machine
 - Firmware v2.3.18-cl: Darkside nonce collection is bounded at 90s including resynchronization retries and returns a protocol result; partial NACK collection reports its Darkside status separately from the transport status
 - Firmware v2.3.19-cl: the hidden-sector static encrypted nonce command (2014) copies the requested sector range into its reply instead of the untouched sector-zero buffer, initializes that buffer and rejects invalid sector ranges before touching the reader. Full FM11RF08S collection now requires v2.3.19-cl; 2.3.17 and 2.3.18 read the right block but could return stale sector-zero evidence

## [v1.5.42][2026-11-12] · firmware v2.3.17-cl
### Summary
 - ChameLab: static encrypted nested MIFARE Classic recovery follows Proxmark3's candidate pipeline end to end and can recover the hidden FM11RF08S sector with firmware v2.3.17-cl
 - ChameLab: sharing a device no longer drops when the computer would sleep, and stopping a share closes the relay link cleanly
 - Firmware: static encrypted nonce captures authenticate each sector's first block, matching Proxmark3

### Details
 - ChameLab: static encrypted nested recovery, both manual and inside Auto, runs the full Proxmark3 candidate pipeline - it prepares the missing A and B lists, intersects their seed sets, orders paired seed buckets, prioritizes keys repeated across sectors and batch-checks global reuse candidates. It keeps every sector list for cross-sector ranking on all platforms instead of a bounded working set, confirms each inferred key by RF and shortens a key's paired list once confirmed. The cross-sector reuse pass checks up to 8000 keys and the duplicate-priority pass is skipped above 8000, matching Proxmark3
 - ChameLab: static encrypted nested can recover the hidden FM11RF08S sector on Classic 1K cards. With firmware v2.3.17-cl the host makes a separate confirmed capture of sector 32 at block 128, and its recovered keys join reuse and pair reduction without adding a sector to the card dump; on older firmware or cards without it, a rejected optional capture leaves the normal-sector evidence intact
 - ChameLab: sharing a device keeps the computer awake, so a share no longer drops when the machine sleeps or turns off the display; leaving or stopping a share no longer cancels the pending receive, so the relay closes the link cleanly and tells a normal stop from a dropped connection
 - ChameLab: the computer is also kept awake during attacks and other long operations
 - Firmware v2.3.17-cl: static encrypted nonce captures authenticate each sector's first block instead of its trailer, matching Proxmark3; the hidden FM11RF08S sector 32 is read at block 128, where earlier firmware addressed trailer 143
 - Relay: raised the per-share memory limit from 64 to 128 MB to stop swapping under load, and it now logs how long each share and peer lasted and why it ended

## [v1.5.41][2026-11-12] · firmware v2.3.16-cl
### Summary
 - ChameLab: Auto recovers the keys of a MIFARE Classic card on its own: it tries every found key on the rest of the card and picks the attack that fits the card
 - Firmware: static encrypted nonces can be collected with a known ordinary sector key when no backdoor key works
 - ChameLab: the browser version installs firmware over Web Serial and Web Bluetooth

### Details
 - ChameLab: Auto in the MIFARE Classic recovery panels (read and target card) recovers the missing keys on its own. Every known or newly found key is first checked on all remaining sectors, A and B, in firmware batches, and readable B keys in sector trailers are reused, so a key that took minutes to find can open the rest of the card. With Known card keys selected, the keys saved for the card's UID are tried at their saved sectors first. Then Auto checks the static encrypted backdoors and, for the keys still missing, picks Nested, Static nested or Hardnested by the card's PRNG, or Darkside and the selected dictionaries while no key is known yet; a failed attack leaves its keys to the next method, and Stop keeps the found keys and the partial read. When only a capture at the original reader can help, Auto says how to continue with mfkey32
 - ChameLab: static encrypted nested checks the selected dictionaries against the captured nonces on the computer and sends only matching candidates to the card; it also tries the backdoor key `73B9836CF168`
 - ChameLab: the manual Static encrypted nested no longer searches saved and factory keys first: it starts with nonce collection and keeps the keys already in the dump
 - ChameLab: the MIFARE Classic recovery toolbar shows Key dictionaries, Options, Auto and Try keys as separate buttons, followed by the attacks
 - ChameLab: scanning a MIFARE Classic card automatically checks its recovery methods; the separate Check recovery methods button is removed
 - ChameLab: the browser version installs firmware over Web Serial and Web Bluetooth. The first time, the browser asks to pick the Chameleon's bootloader in its device list (Select bootloader in the update dialog); later updates over USB find it on their own
 - ChameLab: in the hex editor on a touch screen, a long press selects a byte and dragging extends the selection; handles at both ends adjust it, and a bar above it offers Copy, Paste and Select all without opening the keyboard
 - ChameLab: the byte count at the right of a hex field is a compact number on a shaded area, and hex digits sit in the middle of the field
 - Firmware: a new command (2023) collects static encrypted nonces with a known ordinary sector key when no backdoor key works; a readable all-zero B key in a sector trailer is accepted, and a radio error during a key check is reported instead of being taken for a wrong key

## [v1.5.40][2026-11-11] · firmware v2.3.15-cl
### Summary
 - ChameLab: Share this device lets someone use your Chameleon from another computer over the internet: they connect with a code such as RU1-ABCD-1234
 - ChameLab: faster key recovery: Darkside up to 20 times, static encrypted nested about 3 times, nested about 1.4 times
 - ChameLab: static encrypted nested reads default-key cards without cryptanalysis and no longer runs a long fruitless search on ordinary backdoored cards

### Details
 - ChameLab: Share this device on the Connect page (desktop app) shares the selected Chameleon through the fastest of five relay servers (Turkey, Bulgaria, Germany, Russia, USA) and shows a code such as RU1-ABCD-1234. Connect to a shared device with that code, on another computer or an Android phone, works with the Chameleon as if it were plugged in. While sharing, the Connect page shows only the shared Chameleon, the code, who is connected (user@computer) and the traffic both ways. One person at a time; they can leave and connect again with the same code, and Stop sharing ends it. Connections to the relays are encrypted, with each server's certificate built into the app; the browser version can't connect to shared devices
 - ChameLab: Static encrypted nested first checks known and factory keys, so default-key cards finish without cryptanalytic recovery; a second capture checks that encrypted nonces are static before calculating candidates, avoiding a long fruitless search on ordinary backdoored cards
 - ChameLab: nested, static encrypted nested and Darkside recovery share the first Crypto1 candidates, run independent groups in parallel and check Darkside prefixes in batches: on a desktop Darkside is 7 to 21 times faster, static encrypted nested 3 to 3.7 times, nested 1.4 to 1.5 times
 - ChameLab: the Connect buttons have a new icon, the big Connect button no longer stretches across the card, and single-line text boxes keep their text vertically centered
 - ChameLab: Load and Save in HF sniffing no longer change Capture to Listening; the label changes only during a capture
 - ChameLab: HF sniffing shows each frame's time from capture start and the pause after the previous frame. Firmware v2.3.15-cl records frame boundaries with a hardware timer; Proxmark3 `.trace` files retain timing on load and save, and older firmware still works without measured times

## [v1.4.39][2026-11-10] · firmware v2.3.14-cl
### Summary
 - ChameLab: much faster MIFARE Classic dictionary key recovery: the firmware checks keys in batches instead of one authentication per key, most noticeably on a phone over Bluetooth
 - ChameLab: Try keys has key search options: search method, start sector and sector order
 - ChameLab: T55XX password recovery by dictionary no longer stops early when a read misses the tag

### Details
 - ChameLab: recovering MIFARE Classic keys by a dictionary checks the dictionary in batches with one firmware command each (8 keys over USB, 32 over Bluetooth) instead of one authentication per key, much faster, most on a phone over Bluetooth; when a batch opens a sector with key A, the firmware reads key B straight from the sector trailer. The dictionary is checked once: after the batch pass, the per-sector search only retries keys that opened other sectors. Found keys and progress show while a batch runs, and a failed batch falls back to checking key by key. Firmware without the batch command still checks key by key
 - ChameLab: a settings button next to Try keys opens the key search options, remembered between runs: Search method (One key at a time, Batches across all sectors, Batches in one sector), Start sector (First sector or the selected one) and Sector order (Sequential or Random)
 - ChameLab: T55XX password recovery by a dictionary no longer aborts on a wrong key when a read misses the tag: a read of the original ID already proves the write was ignored, and the check that the tag is intact retries up to three reads
 - ChameLab: in the T55XX password settings the Keep hint lines up with the Clear hint

## [v1.4.38][2026-11-10] · firmware v2.3.14-cl
### Summary
 - Firmware: T55XX writes no longer fail or corrupt the tag when the commands come slowly, such as over Bluetooth
 - ChameLab for Android: a copy installed from Google Play is updated by Google Play

### Details
 - Firmware: a T55XX block write powers the tag up for 10 ms instead of 1 ms before the first command, since the field is off between writes and a tag left long enough (over Bluetooth or a slow USB host) discharged and missed the command
 - ChameLab: a copy installed from Google Play no longer checks GitHub for app updates, Google Play updates it; the CI also builds the Google Play bundle (.aab)

## [v1.4.37][2026-11-10] · firmware v2.3.13-cl
### Summary
 - ChameLab: faster hardnested key recovery
 - ChameLab: Known card keys in the T55XX dictionary picker, and All/None shortcuts in the dictionary pickers
 - Firmware: a button press made during the wake-up animation is no longer lost

### Details
 - ChameLab: fully managed, portable hardnested optimizations with parallel page reduction and candidate filtering, cached partial sums and improved guess ordering; [comparison with ChameleonUltraGUI 1.4](software/benchmarks/hardnested/GUI-1.4-OPTIMIZED.md)
 - ChameLab: the T55XX password dictionaries (Tools and the card editor's T55XX write) offer Known card keys, the passwords learned for every tag, selectable like any dictionary; the scanned tag's own learned password is tried first only while Known card keys are checked. Both pickers list Known card keys, the built-in keys, a divider, then the dictionaries
 - ChameLab: the dictionary pickers (MIFARE key recovery and T55XX passwords) have All and None shortcuts next to the header
 - ChameLab: when no T55XX password matches, the Found and New rows read Not found and Not set in red instead of a sentence; on success both show in green
 - ChameLab: in Cards, a scanned card that is already saved no longer offers Save/Discard and no longer asks before switching to another card
 - Firmware: a second button press within about a second of a button wake-up is no longer lost while the power-on animation plays

## [v1.4.36][2026-11-09] · firmware v2.3.12-cl
### Summary
 - ChameLab: T55XX password change in Tools and in the card editor's T55XX write: a known password or a dictionary attack, then Keep the tag's password, Clear it to the default or Set a new one; the password is remembered for the tag in Known card keys
 - ChameLab: key dictionaries hold keys of 4 to 16 bytes, also of different lengths in one dictionary, and the card editor's Save keys menu puts a card's known keys into a dictionary or a `.dic` file
 - ChameLab for Android: firmware update over USB

### Details
 - ChameLab: on a short window the Cards and Dictionaries lists and the dictionary keys scroll under the page title: the list (or the key editor) fills the page while it can, and once the window is too short for it the whole area under the title scrolls
 - ChameLab: long explanatory captions (Tools, the key editor, Add card, Settings, device settings) shrink to one line when the page is short of height, such as a phone in landscape or with the keyboard up; the tooltip shows the whole text
 - ChameLab: when the page is short of height, the gaps between its blocks and the padding above and below their content are smaller
 - ChameLab: the battery and operating mode cards on the Chameleon page go one per row before they get too narrow for their content
 - ChameLab: key dictionaries hold keys of 4 to 16 bytes, also of different lengths in one dictionary: in the hex editor each row is as long as its key, typing after the last byte lengthens it, Backspace and Insert delete and insert bytes, and pasting several lines adds a key per line. The list filters by key length; MIFARE Classic recovery takes the 6-byte keys of every dictionary, T55XX recovery the 4-byte ones
 - ChameLab: pasting into a hex editor from a phone keyboard's clipboard (or with Win+V) no longer crashes the app when the paste adds rows, and a pasted key list keeps one key per line; a paste with `#` comment lines is no longer ignored
 - ChameLab: the hex editor shades every other row (a row wrapped over two lines counts as one); a key that fills whole lines no longer trails an empty line for its next byte, which appears once the caret moves past the last byte; the current row is highlighted only while the editor has focus
 - ChameLab: scrolling no longer judders while an app update is available: the pulsing update icon in the top bar used to redraw the whole window at the display's rate (120 times a second on some phones); it now steps 10 times a second
 - ChameLab: a scrolling long name (a card in a slot, the active slot) no longer keeps the app redrawing while it rests at either end or is scrolled out of view
 - ChameLab: a Save keys menu in the card editor puts the card's known keys (MIFARE Classic keys A and B without the unknown ones, the Ultralight EV1 / NTAG password) on the clipboard, into one of the dictionaries, into a new dictionary named after the card or into a `.dic` file, one hex key per line; a dictionary only gets the keys it does not have yet
 - ChameLab: the dictionary pickers (keys for a dump, T55XX passwords) show each dictionary on a compact line: the switch on the left (a click anywhere on the row flips it), a square of its color, the name sliding when it is too long and the number of keys in a small frame on the right; the Save keys menu lists the dictionaries the same way
 - ChameLab: menu buttons in the card editor (Export, Save keys) shown as icons only when space is short are padded, so the icon no longer touches the frame
 - ChameLab: Known card keys keep every learned card with its type: MIFARE Classic keys, the NTAG / Ultralight password and now the T55XX password, saved by the ID the tag broadcasts after a T55XX password recovery or write and tried first the next time that tag is written. The editor lists all of them with the type next to the UID, filters by card type (as well as by UID, card name or type in the search), edits a password card's 4-byte password and lets a card learned before types were kept be given one; the stored file is in a new format, older backups still restore, but a backup made now cannot be restored by an older version
 - ChameLab: the T55XX password panel in Tools is reworked. Current key: Know (a 4-byte password) or Dictionary attack (a Key dictionaries button with the number of keys in a small frame). New key: Keep, Clear (writes the default 20206666) or Set (a password typed below). Keep leaves the tag's password and protection as they were, and an unprotected tag stays unprotected
 - ChameLab: T55XX in Tools: Start shows only while a Chameleon is connected and turns into Cancel in place (Esc cancels) with the progress beside it; the UID, the matched and the new key show as spaced hex, and a Save keys menu saves the recovered password to the clipboard, a dictionary, a new dictionary or a `.dic` file
 - ChameLab: writing to a T55xx tag from the card editor has the same password settings as Tools: a known password or a dictionary attack, then Keep, Clear or Set
 - ChameLab for Android: firmware update over USB (a device connected over USB could not be flashed)
 - ChameLab for Android: leaving with a double Back closes the app and disconnects the device; from Android 12 the app used to stay in the background with the device connected
 - ChameLab for Android: after coming back from the background, the room kept for a keyboard that is gone is released

## [v1.4.35][2026-11-05] · firmware v2.3.12-cl
### Summary
 - CLI: the command line client is rewritten in C# on the same protocol and key recovery code as the app; it comes as a single self-contained program for Windows, macOS and Linux, with no Python to install
 - ChameLab: a new logo, in the app and on the website
 - ChameLab for Android: connecting over USB works (the device used to restart a second after connecting)

### Details
 - CLI: the command line client is rewritten in C#: it shares the protocol, card models and key recovery (darkside, nested, static nested, hardnested, Ultralight C) with the app instead of the Python client and its native solvers. Every command, flag and file format of the Python client is kept, with history and Tab completion, repeated `-c` / `--command`, Ctrl+C to stop a command and meaningful exit codes. The release carries it as `client-windows.zip`, `client-linux.zip` and `client-macos.zip`, a self-contained `chamelab` program that needs neither Python nor .NET
 - CLI: the development tools are in C# too (hardnested table import and code generation, benchmarks, the MIFARE Classic 4K reader, release packaging and announcements); the DFU helper scripts moved to `firmware/tools`
 - Website: the home page says the CLI is written in C# and shares the app's code
 - Website: the download page shows a release's summary with a link to the full changelog; the Telegram and Discord announcements do the same
 - ChameLab: a new logo, a geometric redraw of the chameleon with the gear: the app icon, the Android splash screen, the Windows window and .exe icon and the top bar mark (in place of the ChameleonUltra picture)
 - Website: the header shows the new logo in place of the "C" badge, without the dot after ChameLab; the website and the web app (app/ and dev/) have the new favicon (the web app had the browser's default one)
 - Website: the home page headline has no dot, and "The lab for your" is set smaller above "Chameleon"
 - Website: the home page hero shows the ChameLab logo in place of the large ChameleonUltra photo
 - Website: headings no longer end with a period
 - Website: on the download page the web app button comes first, across the whole row, and the firmware packages go two to a row: ChameleonUltra above, ChameleonLite below, and the two SWD firmware binaries share the whole row; on a narrow screen they go one to a row. The command line client comes before the firmware
 - ChameLab: connecting over USB on Android works: the device restarted a second after connecting (the app showed an error for a moment and went back to Connect), because the app sent the next command before it had read the reply to the previous one; over Android USB it now waits for each reply first
 - Firmware: replies over USB wait in a queue until the host reads them; a reply made while the previous one was still going out used to overwrite it and restart the device
 - ChameLab: on narrow screens the Rescan button on Connect and the actions of the Chameleon danger zone are laid out like settings: the title gets the full width, the description and the button share the line under it
 - ChameLab: shorter button labels: Add and Choose in the slot editor (were Add saved / Choose saved), Save in the slot editor and the dictionary import (were Save slot / Save dictionary)
 - ChameLab: the Cancel / Discard / Save prompts about unsaved changes have icons, and on a narrow screen the buttons fall back to icons one at a time, Cancel first and Save last
 - ChameLab: Settings has a link to the website, first in the row of community links; short of room, the links drop their labels from the end
 - ChameLab: no empty space at the bottom of Settings and Chameleon
 - ChameLab: Tools shows the two sniffing tiles one under the other when they do not fit side by side untrimmed
 - ChameLab: Settings: the website and community links drop their labels by priority (MAX first, then Discord, Telegram, the website last); the backup buttons are just Export and Import

## [v1.3.34][2026-11-05] · firmware v2.3.11-cl
 - ChameLab: smoother scrolling of long key lists (thousands of keys) and card memory on phones: the hex editor keeps the lines it has drawn in small strips that scrolling only moves, adding one strip at a time as the view nears it; the bytes and row numbers are drawn as batched glyphs, one run per color for each strip, also with a proportional font (Android falls back to Roboto, where every byte was laid out as text of its own and the renderer's memory use made scrolling hitch a few times a second), and the blinking caret no longer redraws the text
 - ChameLab: no more freezes of a tenth of a second every few seconds while scrolling on Android: devices are looked for only while the Connect page is shown (the scan used to keep running on every page while nothing was connected, and each nearby Bluetooth device's advertisements piled up objects that every garbage collection had to check with Android), and the runtime collects its young objects less often
 - ChameLab: hex, keys and code use the bundled Cascadia Mono font on every platform (Android showed them in Roboto, so columns did not line up)
 - Website: the downloads have a page of their own, `download/`; the old `#stable` and `#dev` links lead there, and the app's update button opens it
 - Website: the home page shows the latest app version next to the app, as it does for the firmware

## [v1.3.33][2026-11-05] · firmware v2.3.11-cl
 - ChameLab: Settings picks the update channel: Stable, or Development, which also offers the dev pre-release when it is newer than the latest release. The quiet update check repeats every four hours and keeps a found update when a later check fails, and the top bar update icon pulses while an update is available
 - ChameLab: Cards > Import file and Settings > Import backup read the ChameleonUltraGUI settings export, folder export and desktop shared_preferences.json: nested folders become one-level paths ("Work / Doors"), empty folders are created, and cards already in the library are filed into their folders instead of duplicated. The backup import also brings the dictionaries not yet here
 - ChameLab for Android: the APK also carries 32-bit ARM (armeabi-v7a), so it installs on devices with a 32-bit system, common on Android 8.x
 - ChameLab: the About card links to the community: Discord, plus Telegram and MAX in Russian
 - Website: a new slogan, the community links in the footer and a smaller device picture
 - Website: the Stable release and Development build offer a button per platform with its icon, the one for this device highlighted, and show their part of the changelog; each has its own web app button: the stable web app at `app/` (the top button), the development one at `dev/`. Releases carry the web app as `chamelab-<version>-web.zip`
 - Website: picking a language reloads the page, also when its address has an #anchor

## [v1.3.32][2026-11-04] · firmware v2.3.11-cl
 - ChameLab: the app is translated into German, Spanish, French, Italian, Portuguese, Russian, Chinese (Simplified), Japanese and Korean; the language is picked in Settings and applies right away, without a restart: the window is rebuilt in the new language while the open page, the connection and running operations carry on. The web app bundles the Chinese, Japanese and Korean glyphs it needs and now loads the chosen translation
 - Website: the download page and the guide are available in the same ten languages, picked from the menu or the browser's language
 - ChameLab: Hardnested now uses a shared, fully managed C# port of current Proxmark3 on desktop, Android, iOS and the web; compact state tables reduce memory use and remove the separate native hardnested build dependencies
 - ChameLab: sorting dictionaries and cards by name is now natural: numbers in names compare by value, so A1, A2, A11, A21 instead of A1, A11, A2, A21
 - Firmware: write EM410x IDs onto EM4205 / EM4305 tags (new command 3034): blocks 5-6 get the ID and block 4 the EM410x configuration (Manchester, RF/64, as Proxmark3 writes it); the result is read back with the EM410x reader and a mismatch is reported as an error. Raw word write and read (3035, 3036) take an optional password for tags that require login
 - Firmware: EM4x05 scan now follows the EM4205 / EM4305 datasheet: correct command framing and parity, UID from block 1 and configuration from block 4, read-login and write-login bits from their real positions, and an optional LOGIN password. The previous framing did not match the chip
 - ChameLab: EM410x cards can be cloned onto an EM4305 instead of a T55xx: pick the chip in the writer; the current password field is sent as LOGIN when the tag is write-protected
 - CLI: `lf em 410x write --em4305 [--pwd]`, `lf em 4x05 rdbl` and `lf em 4x05 wrbl`; `lf em 4x05 read` takes `--pwd` and decodes the configuration word

## [v1.2.31][2026-11-03] · firmware v2.3.10-cl
 - ChameLab: Write another writes the same card onto the next tag right away, with the same options, instead of returning to the idle writer; on a Gen2 card whose previous target used the factory key in every sector, the next target is assumed to use it too, so no key recovery is needed first
 - ChameLab: the Write and Write another buttons are brand-blue outline buttons, and the writer's Cancel is a danger button while a write runs
 - ChameLab: NTAG / Ultralight EV1 passwords are remembered per UID in the known card keys (a new `ntagPasswords` section of known-card-keys.json), after a card accepts one on read or write or is given a new one; a read with no password entered presents the remembered one, and a write falls back to it when the card refuses the entered password

## [v1.2.30][2026-11-03] · firmware v2.3.10-cl
 - ChameLab: smooth touch scrolling of the card editor and its memory on phones: the memory editor no longer redraws every line on each frame while the page scrolls it into or out of view

## [v1.2.29][2026-11-03] · firmware v2.3.10-cl
 - ChameLab: the dump button of an Ultralight / NTAG card reads "Read" instead of "Try keys", since these cards are read without key dictionaries
 - ChameLab: an Ultralight EV1 / NTAG dump sends the entered password only when the card's configuration needs it (read-protected pages, protected configuration or a protected NFC counter), so an open card doesn't spend its AUTHLIM attempts on a wrong password
 - ChameLab: the memory editor shows Ultralight / NTAG memory four pages (16 bytes) to a line when there is room, then two or one, so dumps are shorter and NDEF text reads as a whole in the ASCII column
 - ChameLab: the Ultralight / NTAG memory section shows the page strip from the scan on, with the password beside Read and both gone once every page is read; pages the card refuses show as No key, pages lost when the card leaves the field as Error. Password protection moved below the memory, with its settings disabled while protection is off, From page and the attempt limit (now a number box) on a line of their own, and no scroll jump when toggling it
 - ChameLab: the Ultralight / NTAG writer asks for the "Current card password" and sets the target's password settings with the same controls as the card's Password protection, starting from the card's and editable without changing it, or keeps the target's own settings; the card editor's Write button is brand blue
 - ChameLab: the NDEF editor moved into the memory section, which switches between Hex and NDEF for Ultralight / NTAG cards. Records are edited in place and every valid change goes straight into the memory (no Edit / Apply); records are added from the Add record menu, show the kind's icon, keep their kind and are dragged into place by any spot that isn't an input; the bytes they take and what is left on the card are counted, too many in red
 - ChameLab: NDEF records for a phone number, an email, a text message (SMS), a location and a contact (vCard), each with its own fields; links of these kinds read from a card open as them
 - ChameLab: a MIFARE Classic or Ultralight / NTAG card entered manually starts with the memory of a factory-blank card of its type (all blocks and keys known, block 0 / the UID pages following the identity as it is typed), and its memory section has no Read, Try keys or key recovery controls, as there is no card to read
 - ChameLab: Tab moves through every NDEF record's fields in turn instead of skipping the whole list to Add record; the memory heading and its page count share a baseline, with less space above the page strip

## [v1.1.28][2026-11-02] · firmware v2.3.10-cl
 - ChameLab: faster Static encrypted nested recovery: candidate calculation is about 1.4× faster and RF08S A/B seed filtering is 7-7.5× faster in local Windows Release benchmarks. Candidate sets remain identical to the original solver; reproducible benchmarks and regression checks are included
 - Website: a user guide with screenshots covers connecting, slots, card reading, key recovery, dictionaries, sniffing and device settings

## [v1.1.27][2026-11-02] · firmware v2.3.10-cl
 - Firmware: preserve multi-card LF lists when updating from firmware v2.3.6-cl / v2.3.7-cl: read both record formats 04 and 05, keeping every card and its order while ignoring obsolete timing settings. Lists in format 04 are upgraded to 05 on the next slot save. This also recovers lists ignored by v2.3.8-cl if their flash records have not been overwritten
 - Firmware: opening the USB serial port (DTR) stops Bluetooth advertising and disconnects any active BLE client for the whole USB session, preventing BLE radio events from interrupting LF timing. Closing the port or unplugging USB restores advertising; connecting USB only for charging keeps Bluetooth available
 - Firmware: Electra scans wait for the full 13-byte ID instead of returning its 5-byte EM410x prefix. EM410x and Electra decoding also reacquires the Manchester phase after an invalid interval, improving reads that start between frames
 - Firmware: writing a T5577 stores its password and data before enabling password protection in the configuration block. This fixes writes to blank tags that previously enabled protection before their password was set and keeps protected tags rewritable with the chosen password

## [v1.1.26][2026-11-02] · firmware v2.3.8-cl
 - Firmware v2.3.8-cl / ChameLab: multi-card LF emulates one steady card per reader-field appearance and advances to the next card on the next tap, wrapping back to the first after the last card. The next position survives sleep; a battery pull or switching slots restarts at the first card
 - ChameLab: the multi-card LF editor no longer has time-per-card or silence settings; cycle commands 5907-5909 no longer carry those fields. Update the app and firmware together. Updating the firmware drops lists saved by earlier firmware, while keeping each slot's own card; add the extra cards again after updating
 - CLI / source checkout: `Read-Mfc4k.ps1` runs MIFARE Classic 4K key recovery and reading through the CLI, records recovery, reading and total times in `report.json`, and saves a partial dump after every sector

## [v1.1.25][2026-11-01] · firmware v2.3.7-cl
 - ChameLab: faster managed Nested recovery with reusable Crypto1 workspaces, linear state grouping, table-based key extraction and radix sorting; desktop and mobile use available CPU cores for independent nonce candidates
 - ChameLab: Nested compares measured recovery and authentication times when choosing whether to try known keys before a fresh attack, avoiding long key-reuse passes when recovery is faster
 - ChameLab web: Nested, Static nested, Static encrypted nested, Darkside and mfkey32 calculations run in a reusable Web Worker, keeping the interface responsive and allowing Stop to interrupt calculation immediately
 - ChameLab web: Release publishing enables managed WebAssembly AOT to speed up key recovery; the algorithms remain C#, with a larger download and longer publish time

## [v1.1.24][2026-11-01] · firmware v2.3.7-cl
 - ChameLab: Nested, Static nested and Hardnested try keys already found for the card before attacking each unknown sector key, for both A and B; keys with more successful uses are tried first. A final pass checks newly found keys against earlier unresolved sectors without repeating rejected combinations; RF errors are retried rather than remembered as wrong keys
 - ChameLab: confirmed keys are saved to Known card keys immediately during recovery, including when recovery is later stopped
 - Firmware v2.3.7-cl: ISO14443-4 (T=CL) emulation no longer truncates reader commands of 32 bytes or more (e.g. an EMV GPO with a full PDOL); the received bit count wrapped at 256
 - Firmware v2.3.7-cl: BLE advertising is no longer restarted while a client is connected; it resumes on disconnect

## [v1.1.23][2026-10-31] · firmware v2.3.6-cl
 - Firmware v2.3.6-cl / ChameLab: multi-card LF works with every emulated LF type (EM410x, Electra, HID Prox, ioProx, Viking, PAC, Jablotron, IDTECK, Pyramid), mixed freely in one list; a burst lasts 0.16-0.65 s depending on the type. The cycle commands are replaced by 5907-5909, which carry each card's type and the silence; lists saved by earlier firmware are dropped (each slot keeps its own card), and earlier firmware shows the single-card LF editor. Uploading a card of any LF type now stops emulation meanwhile and clears the slot's list
 - Firmware v2.3.6-cl / ChameLab: connecting and opening Slots no longer runs the slot LED animation several times: a new command reads the multi-card LF lists of all slots at once, without switching the active slot (older firmware keeps the previous way)
 - ChameLab: Hardnested recovery on Android, iOS and the web; local native/WebAssembly calculation with progress, cancellation and a bounded solver memory budget
 - Firmware v2.3.6-cl: the sleep timeout now applies to every restart of the sleep timer, not only after a button wakeup: button presses, end of HF / LF emulation, BLE disconnect and USB power loss no longer cut the remaining awake time to a fixed 3-4 seconds
 - Firmware v2.3.6-cl: multi-card LF silence between cards now looks like the card was taken away: the antenna is detuned (shorted) and the field LED is off for the whole gap, so readers that wait for the previous card to be removed see the next one
 - ChameLab: the Sleep timeout setting is limited to the 5-60 seconds the firmware accepts
 - ChameLab: Cards has a New folder button beside Add card (it opens the new folder with its name ready to edit); in the navigation pane New folder now comes first too. An open folder's Rename and Delete have labels too. These buttons drop their labels only when the list is too narrow, Add card last
 - ChameLab: number fields with − / + buttons use slimmer buttons at phone width and in narrow setting rows, so the value fits

## [v1.1.22][2026-10-30] · firmware v2.3.4-cl
 - Website and README: describe multi-card LF (up to eight EM410x cards cycling in one slot, unique to ChameLab) and stopping any long operation; HF / LF sniffing is no longer listed as on the roadmap
 - ChameLab: switching pages is instant: the pages are built in the background while the app is idle, and then only shown or hidden (it used to be rebuilt and cross-faded every time, about half a second on phones). Pages keep their scroll position between visits
 - Firmware v2.3.4-cl: an LF slot can cycle through up to eight EM410x cards, with configurable time per card and 0-3 seconds of silence between cards in 0.1-second steps. Lists and timing settings persist across restarts and follow slots when swapped; existing single-card slots remain compatible.

## [v1.0.21][2026-10-29] · firmware v2.3.3-cl
 - ChameLab: the memory editor's Clear sector button uses danger styling and a delete icon
 - ChameLab: scanning a new card no longer probes MIFARE Classic recovery methods; Try keys and Check recovery methods are offered first, with attacks shown after an explicit check
 - ChameLab: mfkey32 no longer fails now and then with "The operation was canceled" when the nonces fit more than one key; it reports that no unique key was found. The Crapto1Sharp code, which carries the fix, is now part of ChameLab (ChameLab/Crypto)
 - ChameLab: new Tools page (in place of the old Sniff page) with Sniff HF and Sniff LF; each opens its own view with a Back button, like Add card. Its header (hint and one adaptive row of buttons) stays in place while the results scroll
 - ChameLab: Sniff HF: for 3-30 s the Chameleon answers a reader as the card in its active slot and records the reader's frames and its own answers. Every frame is labelled (REQA, anticollision, SELECT, SAK, AUTH, nonces, Ultralight commands, ISO14443-4 APDUs with AID names and status words), the encrypted part of a MIFARE Classic session is marked, and the card, AIDs and authentications are summed up. Frames have their own virtualized list, one line each when there is room (the meaning goes under the bytes otherwise); a range can be selected (Shift / Ctrl+click, or two taps on a phone) and copied. Reader keys are recovered in the app (mfkey32 from two tries on a block, mfkey64 from one the card accepted) and shown as a green badge. Captures load and save as Proxmark3 .trace files
 - ChameLab: messages no longer cover the Save / Discard bar or need closing. A failure shows under the page (the page ends above it, so nothing moves at the top), with Copy and close buttons; it goes once another operation starts or the page is left. Why edits could not be saved shows in the save bar next to Save. Confirmations are a short notice at the top that clears after 3 s and lets clicks through, and are left out where the result is already on screen (saving, duplicating, deleting)
 - ChameLab: Sniff LF: records 32 ms of the 125 kHz antenna signal with its levels, field gaps, a modulation and clock guess and a Manchester decode at a chosen RF/n clock, plain or inverted. The waveform draws from a min / max pyramid so its cost follows the width, zooms with the wheel, the slider or a pinch (touch screen or touchpad), pans by dragging, has an overview strip framing the part in view, a legend, and a cursor whose sample, time and level are shown under it. The samples are listed in a read-only hex view that draws only the rows in sight. Captures load and save as raw .bin files, also without a device

## [v1.0.20][2026-10-29] · firmware v2.3.3-cl
 - ChameLab: browsing card folders keeps the current card and its unsaved data in the editor without asking to Save / Discard; selecting another card still asks before replacing it
 - ChameLab: unsaved card and dictionary edits survive leaving and returning to their pages
 - ChameLab: Android connects over USB OTG for card scans, reads, writes and device commands; scan vibration works more reliably
 - ChameLab: Gen2 MIFARE Classic writing has a target-card key recovery panel, sector progress and an optional block 0 write; source-card keys can be tried against the target
 - ChameLab: dictionary selections are shared between card reading and target-card key recovery and remembered between sessions; concurrent settings changes no longer overwrite each other
 - ChameLab: clearer key recovery progress and sector states; assigning a card to a slot closes the assignment panel
 - Website: refreshed responsive layout, improved readability and a higher-resolution device image
 - ChameLab: always show the app version under the title; available updates appear as a small icon beside ChameLab, with the title opening the website's Download section. Header details collapse one at a time only when their contents no longer fit

## [v1.0.19][2026-10-28] · firmware v2.3.3-cl
 - ChameLab: MIFARE Classic keys can be recovered with the Hardnested attack (desktop only)
 - ChameLab: hide the empty memory panel when choosing to scan, create or import a card
 - ChameLab: Android shows a splash screen with the ChameLab logo (it was cropped)
 - ChameLab: a card saved without its memory having been read (a new card, a scan, or a dump stopped before any key was found) keeps its sectors unread instead of saving blank memory that showed every sector as read
 - ChameLab: Android connects to the Chameleon over BLE more reliably (LE transport, faster connection interval, acknowledged writes), instead of timing out on the first command
 - ChameLab: mfkey32 now runs from the card editor's attack toolbar using a slot that already holds the card. The progress panel guides reader capture, saves recovered keys against the card's full UID, and prompts for the original card before reading it. Stop becomes a green Done button after completion; cancellation and errors restore the device mode, active slot and emulator settings. The Tools page has been removed

## [v1.0.18][2026-10-27] · firmware v2.3.3-cl
 - ChameLab: a MIFARE Classic dump can recover unknown sector keys with the Darkside, Nested and Static nested attacks, run in the app - the buttons appear next to Dump once a scan has found which ones the card is open to (Darkside when the card is vulnerable and some keys are still missing; Nested and Static nested once at least one key is known, matched to the card's PRNG), and each one reads back the blocks it just unlocked
 - ChameLab: scanning a MIFARE Classic card now detects its PRNG type and whether it is open to Darkside, so the recovery buttons offered fit the card
 - ChameLab: keys recovered for a card are remembered in a read-only "Known card keys" dictionary, indexed by UID, and tried first the next time that card is dumped; it is shown in Dictionaries with its card and key counts

 - ChameLab: dumping a MIFARE Classic card now shows a key grid instead of a plain block strip - one cell per sector (16 per row, so 1K is one row and 4K three), each cell two stacked squares (key A over key B) colored by the key-search state; the key being searched fills up as candidates are tried, and the progress line names the sector and key with a bar for the search. Hover a sector for its blocks and recovered keys
 - ChameLab: the MIFARE Classic dump summary is down to sectors read and time; the rest is on the key grid
 - ChameLab: changing a scanned card's type drops its dump (grid, summary and the memory it read) and sets the dump up for the new type - a MIFARE Classic dump reads as many sectors as the chosen type has, so a card picked as 2K or 4K gets all of them; the type picker of a scanned card only offers types of its frequency (no MIFARE for an LF tag)
 - ChameLab: MIFARE Classic 2K cards keep all 128 blocks when dumped, exported as .bin / .eml or written to a card (they were cut to 1K)
 - ChameLab: a MIFARE Classic dump recovers key A and key B for every sector independently (before it stopped at whichever key opened the sector first), and writes the recovered keys into the sector trailers so the saved dump carries them
 - ChameLab: a MIFARE Classic dump finds keys faster: keys that opened earlier sectors are tried first for both key A and key B, a known key the card rejects is not retried, and the dictionary pass skips keys already tried on the sector
 - ChameLab: stopping a MIFARE Classic dump now keeps what was read so far, so a partial dump can be saved (it was discarded before)
 - ChameLab: the memory editor sets MIFARE Classic sectors apart, each under a "Sector N · blocks a-b" heading, and the memory summary counts complete sectors (15/16 sectors) instead of blocks
 - ChameLab: the key dictionaries picked for a dump are remembered between sessions
 - ChameLab: the Tag type box no longer comes up empty now and then when switching between cards
 - ChameLab: the highlighted page in the navigation and the phone tab bar no longer goes astray when connecting or disconnecting a device

## [v1.0.16][2026-10-26] · firmware v2.3.3-cl
 - ChameLab: the navigation is always shown, starting on Connect; once a device is connected, Connect gives way to Chameleon (formerly Dashboard), which now also holds the device settings and resets. Settings keeps the app-side ones. Without a device the app works with saved cards, dictionaries and settings, so Continue without device is gone
 - ChameLab: narrow screens (phones) get a bottom tab bar with the pages a tap away
 - ChameLab: optional scan sounds and vibration (Settings): a soft chime when a card scan or dump finishes, a buzz when no card is found; vibration on Android, iOS and mobile browsers
 - ChameLab: Add card and Add folder buttons on the Cards item of the navigation pane; Add card opens Cards from any page and starts a new card
 - ChameLab: all text buttons and drop-downs share one height, so swapping Dump for Stop dump no longer shifts the layout
 - ChameLab: the MIFARE Classic and Ultralight emulator settings of a slot are indented under their headings

## [v1.0.15][2026-10-26] · firmware v2.3.3-cl
 - ChameLab: a dragged card shows its tile at its real size on scaled screens (phones); v1.0.14 fixed only the frame around it

## [v1.0.14][2026-10-26] · firmware v2.3.3-cl
 - ChameLab (Android): the navigation pane shows the app version instead of 0.0.0-local
 - ChameLab: a dragged card looks like the card on scaled screens (phones), not a blown-up corner of it

## [v1.0.13][2026-10-26] · firmware v2.3.3-cl
 - Release notes list the SHA-256 checksums of the files
 - v1.0.12 was not published (its release could not be created); its changes ship in this release

## [v1.0.12][2026-10-26] · firmware v2.3.3-cl
 - ChameLab: saved cards can be filed in folders (one level), shown A-Z (Folder 2 before Folder 10) indented under Cards in the navigation pane with their card counts; Cards itself lists the cards in no folder, followed by the folders as tiles, and the back arrow beside a folder's title returns to it. The + on Cards adds a folder, and the pencil / bin buttons on a folder (on hover, or right-click) rename or delete it (its cards go back to Cards). Drag a card onto a folder (in the navigation pane or a tile) to move it there, or onto Cards to take it out; the Folder button of an open card does the same. New and imported cards go into the folder shown
 - ChameLab: the navigation pane keeps its layout while it slides open or shut
 - ChameLab: card, dictionary and slot rows light up on hover like card tiles, and the gaps between rows (and between navigation items) belong to the rows, so a click or hover never falls through
 - ChameLab: a scanned card that is already saved is shown under Already saved, with a tile that opens the saved card

## [v1.0.11][2026-10-25] · firmware v2.3.3-cl
 - ChameLab: writing an LF card to a T55xx tag has Current password and New password fields: the current one unlocks a locked tag, the new one is what the tag is locked with afterwards (empty keeps the current password, or 20206666 for a blank tag)
 - ChameLab: a T55xx write is checked by reading the tag back, so a write that did not take (most often a tag locked with another password) shows an error instead of reporting success
 - ChameLab: tags ChameLab locked earlier with its default password (20206666) can get a new password without entering the current one
 - ChameLab: the Operating mode switch on the Dashboard is sized to its labels

## [v1.0.10][2026-10-25] · firmware v2.3.3-cl
 - ChameLab: mfkey32 key recovery wizard in Tools: puts a blank MIFARE Classic card on a free slot in tag mode, captures a reader's authentication attempts as you present the device, recovers the sector key in the app and saves it to the “Recovered keys” dictionary; the device mode, active slot and the slot it used are restored when you finish or leave the page
 - ChameLab: writing a card shows a block strip like a dump (written, writing, write error, not written) with the progress next to the buttons; Cancel stops the write (blocks already written stay on the card) and then turns into Close
 - ChameLab: the magic card generation chosen or detected for a write is remembered instead of falling back to Gen2
 - ChameLab: unplugging the device during a write or dump no longer freezes the app; the operation ends with “The Chameleon was disconnected.”
 - ChameLab: ATQA is shown high byte first (00 04), as in ChameleonUltraGUI; block 0 of a new card gets it in the right order, and cards or older Flipper files saved with the bytes swapped are fixed on load

## [v1.0.9][2026-10-24] · firmware v2.3.3-cl
 - ChameLab: the web app connects over Bluetooth LE in Chrome / Edge (Web Bluetooth), next to USB; firmware updates still need USB or the desktop / mobile app
 - ChameLab: the Bluetooth scan on Android and iOS lists only devices that advertise the Nordic UART service
 - ChameLab: Settings has a single Save that sends and stores the values, with a bar for unsaved changes and Discard; unsaved edits survive leaving the page
 - Merged upstream ChameleonUltra v2.3.0:
   - Added Farpointe/Pyramid LF protocol support: read and emulate (FSK2a, RF/50); `lf pyramid read`
   - Battery condition hint (`excellent` … `critical`) in `hw battery` and on the device's battery screen, new `DATA_CMD_GET_BATTERY_INFO_EX`
   - More robust FSK demodulation on noisy/DC-offset signals (HID Prox, ioProx)
   - Fix CLI non-interactive help and add one-shot `--command` flag; Python client reformatted with ruff
 - Slot color commands moved to ChameLab's own range: `DATA_CMD_SET_SLOT_COLOR` 1043 → 1900, `DATA_CMD_GET_ALL_SLOT_COLORS` 1044 → 1901 (1043 is upstream's `GET_BATTERY_INFO_EX`); ChameLab needs the new firmware for slot colors
 - Farpointe/Pyramid emulation from apps: new `DATA_CMD_PYRAMID_SET_EMU_ID` (5900) / `DATA_CMD_PYRAMID_GET_EMU_ID` (5901) and `lf pyramid econfig` (`--raw` frame or `--fc`/`--cn` for 26-bit cards)
 - ChameLab: scans Farpointe/Pyramid cards and emulates them in a slot; the card editor builds a 26-bit Pyramid ID from a facility code and card number and shows what an ID decodes to
 - ChameLab: the Dashboard shows the battery condition (Excellent … Critical) on firmware that reports it

## [v1.0.8][2026-10-23] · firmware v2.3.2-cl
 - ChameLab: checks GitHub for a newer version at startup and shows an Update button in the top bar and beside the version in the navigation pane; Settings › About has Check for updates (not in the web app, which is always current)
 - ChameLab: the Connect page finds Bluetooth devices on its own while it is open, with hints that follow the platform's transports

## [v1.0.7][2026-10-23] · firmware v2.3.2-cl
 - Separate versions: releases carry the ChameLab version, the firmware reports its own (v2.3.2-cl) and only changes it when the firmware changes
 - Release files carry their version in the name (`chamelab-1.0.7-win-x64.zip`, `ultra-dfu-app-2.3.2-cl.zip`); the development build is versioned by the commits since the last release (`1.0.7-dev.N`); the download page shows the release date and time

## [v2.3.2][2026-10-23]
 - ChameLab: firmware updates over Bluetooth find and connect to the bootloader reliably; a timeout names the last error
 - ChameLab: the firmware update dialog keeps its width and shows the release notes as Markdown

## [v2.3.1][2026-10-23]
 - ChameLab: the slot's card is matched to Saved cards by UID; the active slot no longer opens by itself on narrow screens
 - ChameLab: compact Dashboard slot strip with the numbers inside the LEDs, and a cleaner active slot line

## [v2.3.0][2026-10-23]
 - Fix wrong data reported by hf 14a sniff on frames containing more than 7 parity bits (@DidierA)
 - Added MIFARE Ultralight C authentication and emulation (@Foxushka)
 - Added per-card slot LED colors: the RGB lines are driven by PWM to show any color, a slot holding an HF and an LF card alternates between their colors; new `DATA_CMD_SET_SLOT_COLOR` / `DATA_CMD_GET_ALL_SLOT_COLORS` and `hw slot color`

## [v2.2.0][2026-07-04]
 - Added Jablotron LF protocol support: read, emulate and T55xx clone (@midlan)
 - Added IDTECK LF protocol support: tag emulation (PSK1 RF/32) and T55xx clone. No reader path yet; PSK demodulation on the envelope-only receive chain is left for a follow-up.
 - Added PAC/Stanley LF protocol support: read, emulate and T55xx clone (@kevihiiin, @danieltwagner)
 - Fix firmware application USB serial number (@taichunmin)
 - Added ioProx LF protocol support (read, emulate and T55xx clone)
 - Added `hf mfu nfcimport` to import Flipper Zero `.nfc` files into MFU/NTAG emulator slots, with `--amiibo` flag for automatic PWD/PACK derivation (@fmuk)
 - Added commands to dump and clone Mifare tags
 - Fix bad missing tools warning (@suut)
 - Fix for FAST_READ command for nfc - mf0 tags
 - Rewrite of the dynamic and static locks logic for NTAG213, NTAG215 and NTAG216; we shouldn't take into account the block lock bits
 - Fixed an issue where we wouldn't be able to change CFG0 and CFG1 for NTAG213, NTAG215 and NTG216 once a password was added even if the cfg bit was reset.
 - Fix for static nested key recovery (@jekkos)
 - Fix LEDs being stuck on after battery check (@suut)
 - Add TCP support for the CLI (@suut)
 - Fix build on Android in Termux (@suut)
 - Fix the issue where some reader cause CU to enter a strange state (@xianglin1998)
 - The transmission performance of USB has been improved (@xianglin1998)
 - Added cmd for set mf1 config 'field_off_do_reset' (@xianglin1998)
 - Fix Windows build (@suut)
 - Added `hf 14a config` to deal with badly configured cards (@azuwis)
 - New Symmetrical LED Animation Mode and Improved Minimal Mode (@WillyJL)
 - Fixed formatting returned keys by static and staticnested (@triplesprawl)
 - Fix MF1 state reset logic and access control conditions (@unkernet)
 - Added support for SEOS credentials (@aaronjamt)

## [v2.1.0][2025-09-02]
 - Added UV, formatter and linter. Contribution guidelines. (@GameTec-live)
 - Extend max packet data size from 512 to 4096 bytes (@Foxushka)
 - HID Prox support (@TeCHiScy)
 - `hf mf elog --decrypt` skip records with found keys (@taichunmin)
 - Added cmd for fetching all slots nicks (@Foxushka)
 - Added `hf mf senested` for recovering keys from static encrypted cards via backdoor (https://eprint.iacr.org/2024/1275) (@Foxushka)
 - Added cmd for faster bulk key checking on one block (~33 keys per second) (@Foxushka, @taichunmin)
 - Added cmd to acquire nonces for static encrypted cards via backdoor (@Foxushka) 
 - Added `firmware/docker-compose.yml` to build firmware in local docker (@taichunmin)
 - Added cmd to acquire nonces for hardnested(Protocol doc need update) (@xianglin1998)
 - Added command to check keys of multiple sectors at once (@taichunmin)
 - Fixed unused target key type parameter for nested (@petepriority)
 - Skip already used items `hf mf elog --decrypt` (@p-l-)
 - Parallelize mfkey32v2 processes called from CLI (@p-l-)
 - Added support for mifare classic value block operations (@taichunmin)
 - Added regression tests (@doegox)
 - Changed git version to version tag instead of dev tag (@taichunmin)
 - Fixed 14A emulate bug and MF1 emulate bug (@spp2000 and @xianglin1998)
 - Fixed `hf 14a raw` command raising `AttributeError` (@augustozanellato)
 - Fixed ATS handling in tags that NAK RATS (@augustozanellato)
 - Changed battery level curves based on experimental measures (@spp2000)
 - Added multithreading on Nested and StaticNested (@xianglin1998)
 - Fixed factory reset hanging (@augustozanellato)
 - Changed fds_write_sync to take length in bytes instead of next multiple of 4 (@doegox)
 - Fixed field LED when LF reading and HF cloning (@doegox)
 - Added renaming of slot into "cloned" when having cloned an ID/UID with a button (@doegox)
 - Fixed spurious LED in battery level, assigned battery level to long press B (@doegox)
 - Changed `hw slot list` to display LF ID & HF anticol data, and names in the --short version too (@doegox)
 - Added colors to CLI help (@doegox)
 - Changed massively CLI, cf https://github.com/RfidResearchGroup/ChameleonUltra/issues/164#issue-1930580576 (@doegox)
 - Changed CLI help: lists display and now all commands support `-h` (@doegox)
 - Added button action to show battery level (@doegox)
 - Added GUI Page docs (@GameTec-live)
 - Changed CLI threads polling into blocking reads, to reduce CPU usage (@doegox)
 - Added support for timestamped comments in CLI via `rem`, `;`, `%` or `#` (@doegox)
 - Fixed watchdog trigger during `hw factory_reset` (@doegox)
 - Added PyInstaller support for CLI client (@augustozanellato)
 - Added proper Mifare Ultralight (original, C, EV1) / NTAG (213, 215, 216) emulation (@turbocooler).


## [v2.0.0][2023-09-26]
 - Added `hw slot nick delete` and DELETE_SLOT_TAG_NICK (@doegox)
 - Changed APP_FW_VER now deduced from git tag vx.y.z (@doegox)
 - Changed initial button wakeup from 4 to 8 seconds (@aramova)
 - Added MIFARE Ultralight reading features (@FlUxIuS & @doegox)
 - Fixed MF1 write mode SHADOW was not preserved properly (@doegox)
 - Changed field LED now active also in reader mode to indicate that reader is powering the field (@doegox)
 - Changed slot enabled logic: now we have separate enabled_hf and enabled_lf, changed GET_ENABLED_SLOTS and SET_SLOT_ENABLE (@doegox)
 - Changed tag type enum to be ready for new types, changed stored slotConfig and GET_SLOT_INFO (@doegox)
 - Added HF14A_RAW and its support in `hf 14a raw` (@xianglin1998)
 - Removed MF1_DETECT_DARKSIDE (@doegox)
 - Added MF1_STATIC_NESTED_ACQUIRE and its support in `hf mf nested` (@xianglin1998)
 - Changed `hf 14a scan`: Automatically send RATS to 14443-4a tags (@augustozanellato)
 - Changed Darkside: use LEDs for visual feedback of attack progression (@doegox)
 - Changed Darkside: longer RF field off for reset and longer CLI timeout (@doegox)
 - Fixed Darkside: parity byte-to-array bug made it low probability to succeed (@doegox)
 - Changed `hw detection decrypt` show progression and remove duplicate keys (@doegox)
 - Changed dynamic cmd_map_init() by static cmd_map initialization (@doegox)
 - Changed `hf slot list` to add clarity and colors (@doegox)
 - Changed `hf mf sim` and `hf mf info` to support ATS (still to be used in actual emulation) (@doegox)
 - Changed `hf mf eload` and `hf mf eread`: uploads/downloads are now 30x faster (@doegox)
 - Changed CLI HF14AInfo logic merged inside HF14AScan for more consistent display of the results (@doegox)
 - Added guessed type information for NXP tags, and reorganization of HF information part. (@FlUxIuS)
 - Changed `hw raw` to detail status message (@doegox)
 - Changed CLI to query capabilities on connect, not on every single command if device does not support get_device_capabilities (@doegox)
 - Changed CLI to not instanciate ChameleonCMD on every single command (@doegox)
 - Changed massively the protocol and its handlers for more consistency and easier maintenance and future dev (@doegox)
 - Added `hf settings blepair` command to get and set ble pairing enable state, and default disable ble pair (@xianglin1998)
 - Added `hf mf info` command to get UID/SAK/ATQA from slot (@Foxushka)
 - Added `hw raw` to send raw command to Chameleon (@Foxushka)
 - Added command to fetch all available commands from Chameleon and test if Chameleon supports it (@Foxushka)
 - Fixed ChameleonLite emulation bug (@spp2000)
 - Fixed MFC emulation issues with OEM readers, also temporarily disabling NFC_MF1_FAST_SIM (@xianglin1998)
 - Fixed Chameleon crash during BLE pairing (@Foxushka)
 - Fixed CLI takes into account Lite refusing to enter Reader mode (@doegox)
 - Added BLE Security support (@xianglin1998)
 - Added `hw settings blekey` to get and set ble connect key (@xianglin1998)
 - Added `hw ble bonds clear` to delete all ble bonds (@xianglin1998)
 - Fixed argument completion bug inserting additional hyphens (@szymex73)
 - Fixed device address not the same within app (@taichunmin)
 - Added initial version of the user guides (@GameTec-live)
 - Added support for pasting several command lines at once with prompt_toolkit (@doegox)
 - Added support for interrupting sleep sequence with a button press during animation (@doegox)
 - Fixed logs corruption and app reset on FDS write, added logs flush on sleep (@doegox)
 - Added support for long-press of buttons (@nemanjan00)
 - Changed `hw slot delete`, now it can always delete from slot (@augustozanellato)
 - Changed CI pipeline (@augustozanellato)
 - Added offline copy EM card uid for btnpress (@nemanjan00)
 - Added offline copy ic card uid for btnpress (@xianglin1998)
 - Added `hw settings btnpress` to get and set button press function (@xianglin1998)
 - Added `hw battery` to get battery information (@xianglin1998)
 - Added `hw slot delete` to delete HF or LF out of a HF+LF slot (@augustozanellato)
 - Changed CLI prompt autocompletion, saved history and internal cmd registration (@szymex73)
 - Fixed SDK NFC IRQ handler busy loop (@doegox)
 - Added `hf mf eread` to download slot dump to file (@domints)
 - Added `lf em sim get` and old `lf em sim` is now `lf em sim set` (@domints)
 - Changed MF1 command ids (@domints)
 - Changed nonce randomness on nested auth for hardnested attack (@Foxushka)
 - Added commands to configure MF1 emulation magic modes and more (@Foxushka)
 - Added `hw factory_reset` to wipe user data (@augustozanellato)
 - Changed slot nickname encoding gbk -> utf8 (@doegox)
 - Added 5-second watchdog (@doegox)
 - Added option to enable NRF_LOG UART on SWO pin (@doegox)
 - Added `hw slot list` (@Foxushka)
 - Added `hw version` (@nemanjan00 and @augustozanellato)
 - Fixed data sanity check in MF1 emulation (@sgnusov)
 - Fixed settings/dumps/nicks data corruption in flash (@doegox)
 - Fixed slot LED on button wake-up (@doegox)
 - Added support for init, reset and migrate settings (@augustozanellato)
 - Added support to save settings in flash (@domints)
 - Added `hw settings animation` to configure startup animation (@domints)
 - Fixed compilation warnings from SDK (@doegox)
 - Changed TagSenseType, TagSpecificType and SlotNumber enums (@F9Alejandro and @doegox)
 - Added support for 7-byte UID MF1 emulation (@xianglin1998)
 - Added high perf MF1 emulation (@xianglin1998)
 - Added udev rules file (@iceman1001)
 - Added documentation to use BlackMagicProbe out of ST-Link and show RTT NRF_LOG (@doegox)
 - Added `hw chipid` and `hw address` (@gentilkiwi)
 - Added helper scripts to enter DFU from USB or BLE and flash over DFU (@doegox)
 - Fixed recv thread exception after `hw dfu` (@doegox)
 - Fixed entering sleep after BLE disconnection (@doegox)
 - Added ChameleonLite and ChameleonUltra hardware resources (@xianglin1998)
 - Added NTAG21x emulation support (@ca1e)
 - Fixed LF EM410x emulation (@doegox)
 - Added automatic file format detection in `hf mf eload` (@GameTec-live)
 - Fixed CLI exit exception (@doegox)
 - Added CI pipeline, producing DFU packages (@augustozanellato)
 - Added docker toolchain (@augustozanellato)
 - Added automatic port detection (@GameTec-live)
 - Added GET_MF1_DETECTION_STATUS (@Foxushka)
 - Fixed compilation errors with GCC 12 (@Foxushka)
 - Added documentation for JLink (@xianglin1998)
 - Added support for ST-Link and debugging documentation (@derGraph)

## [v1.0][2023-06-06]
