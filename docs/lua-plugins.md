# Lua plugins

ChameLab runs local Lua 5.2 plugins as individual tools in the GUI's Tools list and through the shared terminal/embedded-console commands. Use **Tools > Add tool** to import a package. Each package becomes one tool named by its manifest, with its own icon when supplied. Its actions remain inside that tool's page. Plugins execute on the computer or phone running ChameLab, use the app's existing device connection, and need no firmware changes.

This is API version 1. The API provides typed scalar and byte inputs, logs, package-local modules, byte conversion, plugin-owned storage, basic device operations, slot and Ultralight/NTAG dumps, card library reads and saves, dump and report dialogs, dictionaries, theme/language preferences, offline nested recovery, MFC1K reader-authentication capture, mfkey32 recovery, field-driven combination trials, and known-key storage. Updating existing library cards, other recovery engines, arbitrary RF commands, background event subscriptions, and plugin-provided native UI are future extensions.

## Install and run

The example folders are under `software/chamelab/ChameLab.Plugins/Examples/`. From the repository root, in the terminal CLI:

```text
chamelab -c "plugin install --folder software/chamelab/ChameLab.Plugins/Examples/hello"
chamelab -c "plugin info --id chamelab.hello"
chamelab -c "plugin enable --id chamelab.hello --sha256 REVIEWED_SHA256 --grant storage"
chamelab -c "plugin run --id chamelab.hello --action hello"
```

Replace `REVIEWED_SHA256` with the fingerprint printed by install/info, after reviewing the source and permissions. The example logs a greeting and returns an object with the message, run count, and a binary round trip. Its run count is persisted only after a successful invocation.

To distribute it as a ZIP:

```text
chamelab -c "plugin pack --folder software/chamelab/ChameLab.Plugins/Examples/hello --out hello.zip"
chamelab -c "plugin install --file hello.zip"
```

In the GUI, click **Tools > Add tool > Import ZIP** and choose a ChameLab ZIP, or choose **Import from URL**, paste a direct HTTP/HTTPS link to the ZIP, and press **Download and install**. URL imports show cancellable download progress, enforce the same 1 MiB archive limit even when the server omits its length, and time out after two minutes. Downloads are validated before installation and do not run plugin code. In the browser build, the download server must allow cross-origin requests (CORS); a website's HTML download page is not a ZIP link.

The imported tool opens with **Tool details** expanded so you can inspect its identity and compact permission breadcrumbs, check the trust box, and enable it. It appears alongside the built-in tools in the Tools list. Open its tile, select an action if it has more than one, fill any input fields, and press Run. Cancel stops the active invocation. Tool details has one responsive action row with icons for enable/disable, **Edit Lua**, **Update tool**, and deletion. It shows no SHA fingerprint, previous-version control, or version history. Updating accepts only a ZIP with the same ID; use Add tool for a different tool. Existing installed packages appear automatically in the list. The same `plugin` commands work in Tools > Console; relative paths there use the console's chosen folder.

**Tools > Add tool > New tool** opens the Lua editor with a ready-to-run greeting and a generated local tool ID. Choose `main.lua`, another packaged Lua module, or `manifest.json` from the file selector. The editor supports line numbers, four-space Tab indentation, Shift+Tab to unindent, automatic indentation on Enter, and undo/redo. Edit the manifest to change the name, actions, inputs, permissions, or version. **Check syntax** validates the manifest and compiles every Lua file without executing code or contacting a device. **Save** creates or updates the tool and opens its details for enabling. **Export** writes a portable ZIP without installing it. **Cancel** discards the draft. Installed tools open the same editor through **Tool details > Edit Lua**; their ID stays fixed, modules and icons are preserved, changed packages require review again, and stale edits cannot overwrite a newer installed package. There is no repository browser or catalog downloader.

Plugins can also use ChameLab's shared dialogs. The GUI renders these as native modal panels, including when the plugin runs in the embedded console. The terminal renders questions as prompts and progress as output. Dialogs close when the action finishes, fails, is cancelled, or the Tools page is left.

The `dialog-demo` example exercises confirmation, text input, choices, and cancellable progress without any connected hardware or device/data permissions.

For a broader tour, the [API demo](../software/chamelab/ChameLab.Plugins/Examples/api-demo/README.md) has 12 actions for inputs, dialogs, library pickers, settings, and simulated traces. The [Device Demo](../software/chamelab/ChameLab.Plugins/Examples/device-demo/README.md) adds public HF card scanning, slot switching on RF taps, selecting multiple dictionaries, and local dump inspection. Each example includes packaging and install instructions.

For device-info, connect first, install the `device-info` example, enable its fingerprint with `--grant device.read`, then run action `inspect`.

The [eMRTD reader](../software/chamelab/ChameLab.Plugins/Examples/emrtd/README.md) reads DG1 and the DG2 portrait using BAC or PACE. The standalone CLI and embedded console also provide `hf emrtd info` and `hf emrtd dump`.

For a complete device workflow, see the [MFC1K capture example](../software/chamelab/ChameLab.Plugins/Examples/mfc1k-capture/README.md). It generates a random UID, replaces a chosen HF slot with a blank MFC1K, captures reader authentications for the selected duration, recovers keys, and merges them into Known card keys. Its additional permissions are `recovery.mfkey32` and `known-keys.write`.

Use `plugin list`, `plugin disable --id ID`, `plugin rollback --id ID`, and `plugin remove --id ID` to manage installations. Removal also deletes the plugin's data. Rollback keeps data and requires the restored package to be reviewed and enabled again. Updates retain one previous package and always disable changed bytes, including changes that request no additional permissions. Reimporting identical bytes keeps existing consent. Version ordering is not enforced; the user explicitly chooses each local package.

To delete an installed tool, open the tool and choose the red **Tool details > Delete tool** button. The confirmation names the tool and explains that its saved tool data is removed too. Confirming removes its package, rollback package, consent, and plugin-owned data, then refreshes the Tools list. Cancel leaves the installation intact. Built-in tools have no delete button. Device slots, card-library data, and Known card keys are separate from plugin storage and are not removed.

## Package format

Packages are ZIP archives with `manifest.json` at the root:

```json
{
  "schemaVersion": 1,
  "apiVersion": 1,
  "id": "example.greeting",
  "name": "Greeting",
  "version": "1.0.0",
  "description": "An offline greeting",
  "entryPoint": "main.lua",
  "permissions": [],
  "actions": [{
    "id": "hello",
    "name": "Say hello",
    "inputs": [{
      "name": "name", "label": "Name", "type": "string", "default": "ChameLab"
    }]
  }]
}
```

An optional `icon` manifest field names a PNG or SVG inside the package, for example `"icon": "assets/icon.svg"`. Both formats are limited to 128 KiB. PNG headers are checked before a platform decoder is used, with dimensions of 1-512 pixels on each axis. SVG icons use static vector shapes, groups, gradients, and clipping, with a finite positive `viewBox` or explicit dimensions up to 512 pixels. SVG files are limited to 1024 elements and 32 nesting levels. Scripts, event handlers, DTDs, processing instructions, embedded images, text, and external resources are rejected. Inline styling can reference local paint and clipping definitions. SVGs render as vectors on both the tool tile and page header. A square image with transparency works well. Packages without an icon, or with an image that the platform decoder cannot read, use the standard tool symbol. Icon paths use the same package-local path rules as other assets. Icon bytes are not embedded in CLI info output.

`main.lua` returns a table mapping action IDs to functions:

```lua
return {
    hello = function(args)
        chamelab.log("Hello, " .. args.name)
        return { message = "Hello, " .. args.name }
    end
}
```

Actions receive a table of validated inputs. The GUI keeps each action's form values while the tool is open, including after a failed run or a change of action. Input types are `string`, `boolean`, `number`, `integer`, `bytes`, and `choice`; `required` defaults to false. Defaults must match the declared type. Missing optional fields without defaults are absent. Unknown or duplicate arguments fail before Lua execution. Strings are limited to 8192 characters, numbers must be finite, and integers must be within the exact double range (+/- 9007199254740991).

A choice input declares `choices` with 1-64 unique `{value,label,description?}` records and a `presentation` of `dropdown` (default), `radio`, or `pills`. Its value and optional default are strings matching a declared value. For example: `{"name":"mode","label":"Mode","type":"choice","presentation":"pills","default":"a","choices":[{"value":"a","label":"Option A"},{"value":"b","label":"Option B"}]}`. The same ChoiceSelector renders action forms and dialogs. The dialog-demo package exercises all three presentations in both places.

Byte inputs accept a hexadecimal string or a JSON array of integers from 0 to 255 and reach Lua as a contiguous 1-based byte table. Set `byteLength` for an exact length, and `maxBytes` for the upper bound (default 4096, maximum 4096). For example, `{"name":"uid","label":"UID","type":"bytes","byteLength":4,"default":"01234567"}` uses HexBox. Fixed inputs up to 32 bytes use HexBox; larger fixed inputs and variable dumps use HexEditor, including partial final lines, paste, and undo. A variable dump uses a single resizable byte row, wrapped by the editor; its exact byte count is preserved. The `byte-parameters` example exercises both controls without hardware. Validation rejects an incorrect length or byte value before Lua or device access.

Actions may declare `timeoutSeconds`, from 1 to 1800 (default 30). This is a reviewed execution budget for long interactive workflows. An explicit host-supplied `PluginRunLimits` takes precedence. The MFC1K example uses 300 seconds, including upload and recovery; cleanup can continue briefly after cancellation to restore device state.

In the CLI, supply JSON with `--args` or `--args-file inputs.json` (mutually exclusive). An arguments file avoids nested shell quoting:

```json
{"name":"Alice"}
```

```text
chamelab -c "plugin run --id example.greeting --action hello --args-file inputs.json"
```

An action returns zero or one value. Results support booleans, finite numbers, strings, contiguous 1-based arrays, and objects with string keys. No return value or `nil` becomes JSON `null`; an empty table becomes `{}`. Mixed keys, cycles, functions, userdata, and nonfinite numbers are rejected. Results are limited to 64 KiB, 4096 nodes, 16 levels, 8192 characters per string, and 256 characters per object key. Logs go to the host output; the CLI prints the final result as JSON after them. Exit codes follow existing conventions: 0 success, 1 runtime/permission/limit failure, 2 invalid input/package/result, and 130 caller cancellation.

Package limits: 1 MiB ZIP, 2 MiB expanded, 256 KiB per file, 32 KiB manifest, 128 entries, 32 actions, and 32 inputs per action. IDs use lowercase ASCII letters, digits, dots, underscores, and hyphens, start with a letter, and cannot contain consecutive dots or end in a dot. Versions use the .NET numeric `Version` format. Unknown manifest fields, unsupported schema/API versions, and unknown permissions are rejected.

Archive paths are portable ASCII relative paths. Links, traversal, absolute paths, backslashes, empty segments, and case-insensitive duplicate names are rejected. Archives remain in memory and are never extracted. Lua files must be UTF-8 source; binary chunks are rejected.

`plugin install --folder` snapshots a development folder through the same validator. Files and directories are sorted and ZIP timestamps are fixed, so an unchanged folder produces a stable fingerprint. Symbolic links are rejected. Reinstall after editing; there is no automatic reload during a run.

## Card parser plugins

A plugin can declare a `cardParser` object in `manifest.json` to inspect cards automatically whenever a saved card, a freshly scanned/imported card, or a device slot card is opened:

```json
{
  "schemaVersion": 1,
  "apiVersion": 1,
  "id": "example.transit-parser",
  "name": "Transit parser",
  "version": "1.0.0",
  "description": "Decodes transit card dumps.",
  "entryPoint": "main.lua",
  "permissions": [],
  "cardParser": {
    "tags": ["Mifare1024", "Mifare4096"],
    "timeoutMs": 2000
  },
  "actions": []
}
```

`tags` is an optional list of `TagSpecificType` names (empty or omitted matches all tag types). `timeoutMs` is the execution budget for `parse` (100-10000 ms, default 2000; `can_parse` uses at most 500 ms). Parser-only plugins may declare zero manual `actions`.

The `entryPoint` must return a table exporting `can_parse(card)` and `parse(card)`:
- `can_parse(card)` receives the standard dump table (`PluginCardDump` shape plus `card.language`) and returns `true` if this plugin recognizes the card.
- If `can_parse` returns `true`, ChameLab calls `parse(card)` in the same Lua state. Return `nil` if the card cannot be parsed, or a result table with:
  - `title` (required string), optional `subtitle`, optional `card_number` (or `serial`)
  - `balances`: array of `{ label, value, note? }`
  - `fields`: array of `{ label, value, copyable? }`
  - `subscriptions`: array of `{ name, valid_from?, valid_to?, remaining?, status?, agency? }`
  - `trips`: array of `{ timestamp?, mode?, agency?, line?, from?, to?, fare?, balance_after?, note? }` (`mode` is `metro`, `bus`, `tram`, `train`, `ferry`, `topup`, or `other`)
  - `sections`: array of `{ title, items = { { label, value, copyable? } } }`
  - `warnings`: array of strings

Parser callbacks run only for enabled plugins in a pure read-only sandbox (standard safe Lua libraries, package-local `require`, `chamelab.bytes`, and `chamelab.log`). Device, library, storage, settings, recovery, and UI dialog APIs are not exposed during parsing, so pure parser plugins require no permissions. Multiple matching parser plugins all display their results in the editor. From the CLI, test parsers with:

```text
chamelab -c "plugin parse --file card.json"
chamelab -c "plugin parse --card-id CARD_ID"
chamelab -c "plugin parse --slot 1 --sense hf"
```

## Host API

### Reading and saving card dumps

`chamelab.library.get_dump(id)` returns `id`, `tag`, compact hex `uid`, `sak`, `atqa` (device byte order) and `ats`, plus `blocks`, `block_count`, `blocks_read`, and `complete`. Lua indexes `blocks` from 1. Each row has `block`, the zero-based block or page number, and `read`, which means the saved row contains bytes. Present rows include `hex` with the exact saved bytes, including zeros and bytes from imports or manual edits. Unread rows have `read=false` and omit `hex`. Missing trailing rows of a known tag are included as unread. A complete Classic or Ultralight/NTAG dump has every expected row at its full size and includes the concatenated `dump_hex`. Stored MIFARE trailer bytes can include keys or masked key bytes. A UID-only LF card has an empty `blocks` table and `complete=false`. Reads are limited to 4096 rows and 4096 bytes.

```lua
local card = chamelab.ui.select_card({sense="hf"})
if card == nil then return end
local dump = chamelab.library.get_dump(card.id)
if dump == nil then return end
for _, row in ipairs(dump.blocks) do
    if row.read then print(row.block, row.hex) end
end
```

The same dump shape is returned by slot reads, Ultralight reads, and the file picker. Dumps also include `name`, `folder`, and `color`. When available they include `version`, `signature`, `counters`, and the lists of sectors with masked keys in `unknown_key_a` and `unknown_key_b`. Only the ID from a library dump identifies an existing library entry.

`library.save_card(card)` creates a new entry and returns its assigned ID. Pass a dump table, or construct a card with `tag`, `uid`, optional `name`, `folder`, `color`, and HF identity fields. `sak` accepts a number or one byte of hex. For memory, supply one of `blocks` (snapshot rows), `data` (an array of hex rows, with empty strings for unread rows), or `data_hex` (a full dump). Omit memory to save an identity-only card. The returned `dump_hex` field is derived output and the save reads the snapshot's `blocks`. Saved copies retain gaps and use the library's normal naming, folder, and sync behavior.

```lua
local slot = chamelab.device.read_slot(1, "hf")
if slot.hf then
    return chamelab.library.save_card(slot.hf)
end
```

### Opening dumps and saving reports

`ui.open_dump([title[, raw]])` asks the user for a single dump file and returns `{name, cards}`. The `cards` array uses the app's dump importer and supports formats such as ChameLab and Proxmark3 JSON, Flipper, MCT, and raw MIFARE Classic. It accepts up to 32 cards per file and 256 KiB of input. The cards are available to Lua for the invocation and can be passed to `library.save_card`. Pass `true` as the second argument to receive `{name, hex}` with the original bytes for a plugin's own parser.

`ui.save_report(name, text[, title])` asks the user where to save up to 256 KiB of UTF-8 text and returns the saved file name. Supported extensions are `.txt`, `.md`, `.csv`, and `.json`. The default is `.txt`. Supply a suggested file name without path components. The GUI uses native file dialogs. In the standalone terminal the user types a path, and report export creates a new file. Both calls return nil if the user cancels. The file selected by the user is the only file passed to the operation.

```lua
local file = chamelab.ui.open_dump()
if file == nil then return end
local lines = {}
for _, dump in ipairs(file.cards) do
    lines[#lines + 1] = string.format("%s %s (%d/%d)", dump.tag, dump.uid,
        dump.blocks_read, dump.block_count)
end
return chamelab.ui.save_report("dump-summary.txt", table.concat(lines, "\n") .. "\n")
```

### Common dialogs

`chamelab.ui` exposes host-owned interactions. It does not expose XAML, native controls, or view models. Check `chamelab.ui.available` when an action requires interaction; custom hosts may omit the dialog adapter. Keep a batch action with explicit arguments for unattended use.

| Function | Result |
| --- | --- |
| `ui.message(title, message)` | Show a message and wait for acknowledgement |
| `ui.image(title, message, base64)` | Display an image and caption until dismissed. Supply standard base64 without a data URL prefix. PNG, JPEG and 8-bit grayscale or RGB JPEG 2000 are supported, up to 1 MiB, 4096 pixels per side and 4 megapixels. The terminal opens a separate image window. |
| `ui.confirm(title, message)` | True on confirmation, false on decline |
| `ui.input(title, message, default_value)` | Entered string, or nil on cancellation |
| `ui.choose(title, message, choices, options)` | Chosen ID, or nil; each choice has `id`, `label`, and optional `description`; options accept `presentation` (`dropdown`, `radio`, `pills`) and `default` |
| `ui.select_slot({sense="hf"})` | Slot number 1-8, or nil; shows existing card names/types and initially selects the active slot |
| `ui.select_card({tag="Mifare1024"})` | Selected card metadata, or nil; optional `sense="hf"` or `"lf"` filters by frequency. Uses the dump comparer's full-height, searchable, folder-aware CardPicker, focuses search on opening, and accepts a selected card immediately |
| `ui.select_dictionary({key_length=6})` | Selected dictionary summary, or nil; uses the existing DictionarySelector in single-selection mode |
| `ui.select_dictionaries({key_length=6})` | Array of selected dictionary summaries in library order, or nil on cancellation; uses the same selector with checkboxes and All/None shortcuts |
| `ui.select_card_folder({default="Work/Doors"})` | Selected card-library folder path, `""` for no folder, or nil on cancellation |
| `ui.select_dictionary_folder({default="Keys"})` | Selected dictionary-library folder path, `""` for no folder, or nil on cancellation |
| `ui.progress(title, message, function(report) ... end)` | Return the callback's values; close the progress panel afterward |
| `ui.collect_nonces({timeout_seconds=30})` | Capture summary with `nonces`, `ready_groups`, and `finished_early` |
| `ui.write_card(card_id)` | Request the shared card writing dialog over the current tool after successful invocation completion; requires `library.read`, `device.read`, and `device.write`. Available in the GUI and embedded console. |
| `ui.trial_combinations(keys, {timeout_seconds=900})` | Trial every Cartesian assignment across recovered sector/key-type positions; return `succeeded`, `total`, and a 1-based `index` on confirmation |

Use the `chamelab.` prefix on the table above, for example `chamelab.ui.confirm(...)`. Empty titles select the host's localized default. Slot selection accepts optional `title`, `message`, and `sense` (`hf` or `lf`). It requires `device.read` and reads existing slots without changing them. It shares the SlotPicker and SlotBadge controls used by card loading and mfkey32. Confirmation is separate from slot selection, so an author can explain the specific change before applying it. Card/dictionary pickers require `library.read`, accept optional `title`, `message`, and default ID (`default`), and expose summaries without loading card dumps or dictionary keys. Card selection can filter by exact tag name; dictionary selection can filter by key length in bytes. Use `dictionaries.get(selected.id)` when keys are needed. Selection lists are limited to 4096 library summaries and cancellation returns nil.

`ui.select_dictionaries` accepts the same options as `ui.select_dictionary`, including a single initial dictionary ID in `default`. Select at least one dictionary to confirm. In the terminal, separate the displayed numbers with commas. Each result has `id`, `name`, `folder`, `key_count`, and `key_length`.

Folder selection requires `library.read` and shares the folder picker used by the Cards and Dictionaries pages. The optional settings table accepts `title`, `message`, and an existing folder path in `default` (case-insensitive; omitted or `""` selects no folder). Nested and empty folders are included, with at most 4096 folders per library. The returned path uses the library's spelling and `/` between levels. Check for nil explicitly: `""` is an accepted selection of the library root. In the CLI, choose a displayed number; Enter accepts the default and `cancel` returns nil.

```lua
local folder = chamelab.ui.select_card_folder({title="Choose a card folder"})
if folder == nil then return {cancelled=true} end
for _, card in ipairs(chamelab.library.cards()) do
    if card.folder == folder then print(card.name) end
end
```

Choices are limited to 64 unique nonempty IDs, titles to 200 characters, messages to 4096 characters, and input text to 8192 characters. `progress` supplies a function accepting `{message="Writing", current=3, total=16}`; percentages are optional. Uploading an MFC1K within a progress callback also forwards actual block progress automatically. Open dialogs sequentially; nested modal requests are rejected.

```lua
local slot = chamelab.ui.select_slot({sense="hf"})
if slot == nil then return {cancelled=true} end
if not chamelab.ui.confirm("Replace HF card?", "Replace HF slot " .. slot .. "?") then
    return {cancelled=true}
end
chamelab.ui.progress("Upload", "Writing the card...", function(report)
    chamelab.mifare.prepare_1k(slot, "12345678")
end)
local capture = chamelab.ui.collect_nonces({timeout_seconds=60})
```

The nonce collector uses the current invocation's prepared MIFARE session. It polls matching authentications and shows live counts, per-sector/block/key-type groups, distinct exchanges, and the remaining time. **Finish collection** is enabled when a recoverable group exists; the Lua action then continues, allowing recovery or another operation. Cancel aborts the invocation and restores capture state. The collection timeout is 5-120 seconds. A terminal user can press Enter once a recoverable pair exists; Ctrl+C cancels. Hosts without a terminal finish at the deadline unless cancelled.

Cancelling a progress dialog is reported as `PluginDialogCancelledException`, preserving CLI exit code 130 rather than treating the user action as an execution-limit failure. Blocking questions return false/nil on ordinary decline; action cancellation still closes them and aborts the run. All interaction time counts toward the action's declared timeout. Device plugins retain their existing exclusive connection ownership while dialogs are open.

Combination trials use the prepared MIFARE session, `device.read`, and `device.write`. Candidates use the same records as `mifare.recover()`. Each (sector, key type) is an independent axis: three candidates at one position and five at another produce all 15 trials. Duplicate candidates are removed. A product above 256 fails explicitly rather than skipping candidates. The host rebuilds the selected slot's complete image for each trial, retaining the original capture image's payload and installing one key at every candidate position. Detection is disabled and ordinary reader writes are allowed during trials.

Automatic advancement requires `DeviceState` RF field events. It waits for a clear field, entry, removal, and an 850 ms clear interval; holding the card in the field cannot advance. Events retain short taps between status polls. The success action refers to the displayed combination when pressed, and the native UI disables it before another image is applied. The final candidate stays open for explicit success, cancellation, or timeout, including when it is the only combination. The timeout is 1-1800 seconds, within the action's overall budget. A temporary terminal subscription is disabled during cleanup; the GUI's existing subscription is preserved.

### Device and data operations

All calls use dot syntax. Host functions can await work internally; Lua resumes when they finish. A fresh Lua state is created for every action. The API version is available as `chamelab.api_version`.

| Function | Permission | Behavior |
| --- | --- | --- |
| `chamelab.log(...)` / `print(...)` | None | Append a tab-separated log line |
| `chamelab.sleep(milliseconds)` | None | Cancellable delay, 0-30000 ms |
| `chamelab.elapsed_ms()` | None | Monotonic milliseconds since this invocation's runner was created |
| `chamelab.bytes.random(count)` | None | Cryptographically random bytes as a 1-based table, 1-4096 bytes |
| `chamelab.bytes.from_hex(hex)` | None | Hex to a 1-based table of byte values |
| `chamelab.bytes.to_hex(bytes)` | None | Contiguous byte table to uppercase hex |
| `chamelab.storage.get(key)` | `storage` | Return a string or nil |
| `chamelab.storage.set(key, value)` | `storage` | Set a string; nil deletes the key |
| `chamelab.device.info()` | `device.read` | Return model, firmware, git version, and mode |
| `chamelab.device.capabilities()` | `device.read` | Sorted array of supported command IDs |
| `chamelab.device.active_slot()` | `device.read` | Read the active slot, 1-8 |
| `chamelab.device.read_emrtd(access)` | `emrtd.read`, `device.read`, `device.write` | Read an ISO 14443-A eMRTD in a persistent session. Supply `{mrz="..."}` for the second TD3 line, `{number="...",birth="YYMMDD",expiry="YYMMDD"}` or `{can="123456"}`. Returns `authentication`, `number`, `surname`, `given_names`, `issuer`, `nationality`, `birth`, `expiry`, `sex`, `hashes` (EF.SOD comparison) and optional base64 `portrait` for `ui.image`. Restores the previous reader mode. |
| `chamelab.device.scan_hf()` | `device.read`, plus `device.write` if the device must switch to Reader mode | Scan for ISO 14443-A tags and return public `uid`, `atqa`, `sak`, and `ats` as hex strings. Returns an empty table when no card is found and restores the prior device mode after the scan. |
| `chamelab.device.wait_for_tap(timeout_seconds)` | `device.read` | Wait for one RF field entry and removal in emulator mode. Return true after 850 ms outside the field, or false after the timeout (an integer from 1 to 60 seconds). Requires firmware with `DeviceState` support. |
| `chamelab.device.set_active_slot(slot)` | `device.write` | Select a slot, 1-8 |
| `chamelab.device.load_card(slot, card, options)` | `device.write`; `library.read` for a library ID | Load a saved library card ID or an in-memory card table into the corresponding HF/LF side of slot 1-8 and persist it. Optional `activate=true` selects the slot in emulator mode; default false preserves the previous active slot and mode. No picker is opened. |
| `chamelab.device.read_slot(slot[, sense])` | `device.read`; also `device.write` when legacy firmware needs a temporary slot change | Read the primary card on each requested side of slot 1-8. The result has `slot` and an `hf` and/or `lf` card dump with its `enabled` state. An empty side is absent. Optional `sense` is `hf`, `lf`, or `both` (default). Restores the previous active slot after a temporary switch. |
| `chamelab.device.clear_slot(slot, sense)` | `device.write` | Remove and persist only the `hf` or `lf` side of slot 1-8. Clearing LF removes its entire cycling list. |
| `chamelab.device.load_lf_cards(slot, cards, options)` | `device.write`; `library.read` for library IDs | Replace the LF side with an ordered array of 1-8 library card IDs and/or in-memory LF card tables. Options: `mode="each-tap"` (default) or `"in-field"`, `bursts=1` (1-10), `gap_ms=0` (0-3000 in steps of 100), `activate=false`. Requires LF cycle firmware support. No picker is opened. |
| `chamelab.library.cards()` | `library.read` | Copied card metadata: id, name, folder, UID hex, tag, and has_data |
| `chamelab.library.get_dump(id)` | `library.read` | Snapshot of saved card identity and memory, or nil if the card ID is absent. Accepts an ID from `library.cards()` or `ui.select_card()`. |
| `chamelab.library.save_card(card)` | `library.write` | Create a new card from a dump snapshot or an explicit card table. Return the new library ID. |
| `chamelab.ultralight.read([key_hex])` | `device.read`; also `device.write` when switching to Reader mode | Read an Ultralight/NTAG tag. Optional key is the 4-byte password or the 16-byte Ultralight C key in hex. The result is a dump with `card_lost`, `key_not_needed` and, when available, `key_accepted`, `locked_from`, and `pack`. `blocks` contains numbered pages. Restores the previous mode. |
| `chamelab.settings.get(key)` | `settings.read` | Read `theme` or `language` |
| `chamelab.settings.set(key, value)` | `settings.write` | Save a theme (`Default`, `Light`, `Dark`) or installed language code (empty means system) |
| `chamelab.settings.languages()` | `settings.read` | Installed language records with `code` and `name` |
| `chamelab.dictionaries.list()` | `library.read` | Dictionary summaries with `id`, `name`, `folder`, `color`, `key_count`, and `key_length` in bytes |
| `chamelab.dictionaries.get(id)` | `library.read` | Dictionary summary and array of hex-string `keys`, or nil; at most 4096 keys |
| `chamelab.dictionaries.get_keys(id[, offset[, limit]])` | `library.read` | Array of keys in dictionary order, or nil for an unknown ID. Zero-based offset (default 0), limit 1-4096 (default 4096). An empty array indicates the end. |
| `chamelab.dictionaries.decode(text, name)` | None | Decode plain-text keys using the existing dictionary importer; at most 64 KiB text |
| `chamelab.dictionaries.save(dictionary)` | `library.write` | Create a new dictionary with a unique name from at most 4096 hex-string keys; optional `key_length` in bytes for an empty dictionary; return its ID |
| `chamelab.dictionaries.add_keys(id, keys)` | `library.write` | Append missing keys to an existing dictionary; return the number added |
| `chamelab.dictionaries.remove_keys(id, keys)` | `library.write` | Remove matching keys; return the number removed |
| `chamelab.dictionaries.replace_keys(id, keys)` | `library.write` | Replace all keys, retaining the dictionary ID and metadata; return the number stored. Pass an empty array to clear the dictionary. |
| `chamelab.dictionaries.rename(id, name)` | `library.write` | Set the dictionary name; return true if the ID exists |
| `chamelab.dictionaries.move(id, folder)` | `library.write` | Move the dictionary to a folder path (empty for root); return the resolved path, or nil if missing |
| `chamelab.dictionaries.delete(id)` | `library.write` | Remove the dictionary and its keys; return true if it existed |
| `chamelab.recovery.nested(capture)` | `recovery.offline` | Use the registered CPU/browser-worker engine; return candidate keys as 12-digit hex strings |
| `chamelab.mifare.prepare_1k(slot, uid_hex, options)` | `device.read`, `device.write` | Upload a blank MFC1K with a 4- or 7-byte UID to HF slot 1-8 and start detection; optional `uid_in_block1=true` copies the UID into block 1 |
| `chamelab.mifare.poll()` | `device.read` | Merge matching non-nested authentications; return `nonces` and `ready_groups` |
| `chamelab.mifare.read_1k(keys)` | `device.read`, plus `device.write` when switching to Reader mode | Read a physical MFC1K using exactly one supplied `{sector,key_type,key}` record per sector 0-15. Returns UID, ATQA, SAK, 64 block records, `blocks_read`, `complete`, and `dump_hex` only for a complete 1024-byte read. Card-masked trailer key bytes remain masked. Restores the previous device mode. |
| `chamelab.mifare.read_block(block, key_type, key_hex)` | `device.read`, plus `device.write` when switching to Reader mode | Read one MFC1K block 0-63 with the specified Key A/B and 12-digit hex key. Returns `uid`, `block`, `sector`, `key_type`, and a 16-byte `hex` string. Restores the previous device mode. |
| `chamelab.mifare.auto_read(options)` | `device.read`, `device.write`, `recovery.device`, plus `library.read` (`dictionary_ids`/`use_known_keys`), `known-keys.write` (`remember_keys`), `library.write` (`save_card`) | Run Auto recovery and read the full MIFARE Classic (Mini/1K/2K/4K) dump. Accepts `dictionary_ids`, `keys`, `use_builtin_keys`, `use_known_keys`, `seed`, `search_method` (`one-sector`/`all-sectors`/`single-key`), `start` (`beginning`/`selected`), `selected_sector`, `order` (`sequential`/`random`), `remember_keys`, `save_card`, `card_name`, and `card_folder`. Returns `uid`, `atqa`, `sak`, `type`, `sectors`, `block_count`, `blocks_read`, `keys`, `key_count`, `missing_keys`, `keys_complete`, `complete`, `blocks`, and `dump_hex` (when all blocks are read, with recovered keys filled in trailers). Restores the previous device mode. |
| `chamelab.mifare.recover()` | `device.read`, `recovery.mfkey32` | Recover keys from this invocation's capture; return records with `sector`, `key_type`, and hex `key` |
| `chamelab.mifare.attack({method="auto", seed=keys})` | `device.read`, `device.write`, `recovery.device` | Run shared reader recovery against one physical MFC1K. Methods are `auto`, `darkside`, `nested`, `static-nested`, `hardnested`, and `static-encrypted`. Optional seed records use sector/key_type/key and are authenticated first. Return uid, keys, key_count, and complete. Restore the prior mode during cleanup. |
| `chamelab.mifare.trial(keys)` | `device.read`, `device.write` | Apply exactly one key per supplied position to the prepared image; no flash or library save |
| `chamelab.mifare.commit(name)` | `device.read`, `device.write`, `library.write`, `known-keys.write` | Read the last applied trial image, persist the slot, save a new card, and remember its confirmed key positions; return `card_id`, `uid`, `saved_records`, and actual hex `keys` |
| `chamelab.known_keys.remember_mifare(uid_hex, keys)` | `known-keys.write` | Merge 1-64 validated MFC1K key records into Known card keys; return the number of unique records supplied |
| `chamelab.known_keys.list([offset[, limit[, family]]])` | `library.read` | List known-card summaries with `family`, `uid`, optional `tag`, `key_count`, and `has_password`. Zero-based offset (default 0), limit 1-4096 (default 4096), optional family filter. |
| `chamelab.known_keys.get(family, uid_hex)` | `library.read` | Return a known card with `family`, `uid`, optional `tag`, hex-string `keys`, MIFARE `positions` and/or hex `password`; nil if missing |
| `chamelab.known_keys.get_keys(uid_hex[, offset[, limit]])` | `library.read` | Page of MIFARE Classic keys in stored order, with the same offset and limit as `dictionaries.get_keys`; empty array if none |
| `chamelab.known_keys.get_positions(uid_hex)` | `library.read` | MIFARE Classic sector key records; empty array if none |
| `chamelab.known_keys.remember_keys(uid_hex, keys[, tag])` | `known-keys.write` | Merge unassigned MIFARE Classic keys; return the number of unique input keys |
| `chamelab.known_keys.remember_positions(uid_hex, records[, tag])` | `known-keys.write` | Merge MIFARE Classic keys and their sector positions (0-39); return the number of records supplied |
| `chamelab.known_keys.remove_keys(uid_hex, keys)` | `known-keys.write` | Remove matching MIFARE Classic keys and positions referring to them; return the number removed |
| `chamelab.known_keys.remember_password(family, uid_hex, password_hex[, tag])` | `known-keys.write` | Store or update a 4-byte Ultralight/NTAG or T55xx/EM4305 password |
| `chamelab.known_keys.delete(family, uid_hex)` | `known-keys.write` | Forget the entire known-card entry and its secrets; succeeds if already absent |

Dictionary edits target the stable ID returned by `save` or `list`. Key arrays are contiguous, 1-based tables of up to 4096 hex strings, each 4-16 bytes. Hex is case-insensitive, and additions/replacements deduplicate by byte value. Add and remove can edit dictionaries larger than 4096 keys in batches; `get_keys` can read those dictionaries in pages. Key edits fail if the dictionary ID is missing, and preserve its name, folder, color, and position. Each key edit is committed together with the library indexes and sync revision.

```lua
local selected = chamelab.ui.select_dictionary({ key_length = 6 })
if selected then
    local added = chamelab.dictionaries.add_keys(selected.id, {
        "FFFFFFFFFFFF", "A0A1A2A3A4A5"
    })
    chamelab.log("New keys added", added)
    -- Read the first page of keys, even from a large dictionary.
    local keys = chamelab.dictionaries.get_keys(selected.id, 0, 100)
end
```

Known-card identity consists of the family (`"mifareClassic"`, `"ultralight"`, or `"t55xx"`) and its hexadecimal UID or LF broadcast ID. The optional tag is an exact ChameLab tag name belonging to that family (for example `Mifare4096`, `Ntag215`, or `Em410x`). MIFARE keys are 6 bytes, and position records use `{sector=0, key_type="A", key="FFFFFFFFFFFF"}`. The `remember_positions` function accepts 1-80 such records. Updating a position also remembers its key. The `get` function reads at most 4096 distinct keys; use `get_keys` and `get_positions` for larger key sets. The existing `remember_mifare` retains its MFC1K behavior.

```lua
local known = chamelab.known_keys.get("mifareClassic", "11223344")
if known then
    local selected = chamelab.ui.select_dictionary({ key_length = 6 })
    if selected then
        chamelab.log("New keys added", chamelab.dictionaries.add_keys(selected.id, known.keys))
    end
end
```

Slot uploads accept a library ID directly, without requiring a picker, or a Lua-owned card table with `tag` (an exact tag name), `uid` (compact hex), optional `name` and `color`, and HF identity fields `sak` (byte number), `atqa` and `ats` (compact hex). LF IDs must match their tag's length. HF UIDs are 4, 7, or 10 bytes; Classic supports 4/7 and Ultralight/NTAG requires 7. Defaults select the usual SAK/ATQA and generate factory-blank block/page memory with matching UID and default access settings. To supply memory, use either `data_hex` (the complete dump) or `data` (a contiguous array of hex block/page strings starting at Lua index 1, which maps to block/page 0). Classic entries are 16 bytes, Ultralight/NTAG entries 4 bytes; any omitted suffix keeps the generated blank contents. The table is validated and copied before uploading, and is never saved to the library. The LF list can mix library IDs and generated tables, including different LF types. Existing slot contents are replaced; cancellation or an I/O failure can leave a partial upload. These writes are not rolled back.

```lua
-- Library card ID, no picker:
chamelab.device.load_card(2, "saved-card-id", { activate = true })

-- HF card generated entirely in memory; no library permissions or save needed:
local uid = chamelab.bytes.random(4)
if uid[1] == 0x88 then uid[1] = 0x04 end
local hf = { tag = "Mifare1024", uid = chamelab.bytes.to_hex(uid), name = "Generated HF" }
chamelab.device.load_card(2, hf, { activate = true })

-- A single LF card or a mixed-source LF list, also without pickers:
local lf = { tag = "Em410x", uid = "0102030405", name = "Generated LF" }
chamelab.device.load_card(3, lf)
chamelab.device.load_lf_cards(3, { lf, "saved-lf-card-id" }, {
    mode = "in-field", bursts = 2, gap_ms = 200, activate = true
})
chamelab.device.clear_slot(3, "lf")
```

The MIFARE API has one capture session per invocation, limited to 1024 distinct matching authentications. `prepare_1k` persistently replaces only the selected slot's HF image. UID hex must contain eight or fourteen digits; a four-byte UID must not begin with 88, the cascade marker. Slot data contains a matching manufacturer block/BCC, SAK 08, ATQA 0400 (4400 for seven-byte UIDs), default trailers, and weak PRNG emulation where supported. Sector positions use 0-15, key types use `A` or `B`, and keys use 12 hexadecimal digits. Known-key writes use the normal database and its existing deduplication/sync behavior. They are independent of plugin-owned storage and persist once committed.

Capture cleanup runs before device ownership is released, including when Lua raises an error or is cancelled. It restores the previous active slot and device mode, and the generated card's pre-capture write/detection settings. It does not restore the overwritten HF image, add a card-library entry, or install the recovered keys into the generated card. The host preflights known-key database availability before any device mutation when that permission is declared.

`mifare.commit` reads all 64 blocks rather than assuming the reader left the trial untouched. Remove the Chameleon from the reader before saving. It creates a new card and remembers the actual readback keys at the trial's positions, including any keys the reader wrote. Slot, card-library, and known-key writes are separate commits; a later failure cannot undo an earlier completed write. Capture cleanup still restores the prior active slot and mode.

Byte buffers are limited to 4096 bytes. Plugin storage is restricted to 64 keys and 64 KiB of UTF-8 keys/values, with key lengths of 1-80 characters. Failed and cancelled runs discard storage changes. A plugin cannot access another plugin's storage. App preferences are limited to theme and language under separate read/write permissions; live GUI changes are applied after the action completes so a language rebuild cannot interrupt device cleanup. Language changes rebuild the visible interface after both tool and embedded-console runs without requiring a restart. Card listing is limited to 4096 items and exposes metadata. Dictionary reads/writes have their own bounded adapters and use the normal library/sync path.

Offline nested captures require unsigned 32-bit `uid`, `distance`, `nt0`, `nt0_enc`, `nt1`, `nt1_enc`, and parity values `par0`, `par1` from 0 to 7. Results are candidates until validated against the card. At most 4096 candidates are exposed. `recovery.offline` does not request or acquire a device connection.

### Upstream catalog review

Reviewed the [default ChameleonUltraGUI plugin catalog](https://github.com/GameTec-live/ChameleonUltraGUI-Plugins/blob/627bdcc1d72120bc96ee7b42e81782f52290b57d/marketplace.json) on 2026-12-11. It contains five plugins and no per-plugin installation or usage counts. They cannot be ranked by popularity from this evidence, so all five were checked. The [upstream marketplace implementation](https://github.com/GameTec-live/ChameleonUltraGUI/blob/d5e391bd8e6facd5996903286a999ded0131d12a/chameleonultragui/lib/plugins/marketplace.dart) identifies this as the default repository.

| Catalog plugin | ChameLab coverage | Matching example folder |
| --- | --- | --- |
| Choose language | Native settings already exist; added validated preference and language-list bindings | `choose-language` |
| Toggle theme | Native themes already exist; added theme preference bindings and deferred GUI application | `toggle-theme` |
| Saved card count | Existing `library.cards()` binding already supplies summaries | `saved-card-count` |
| Create a tiny dictionary | Native dictionaries already exist; added decode, list/get, and new-dictionary storage bindings | `create-dictionary` |
| Offline nested recovery | Native/browser recovery engines already exist; added a validated offline nested binding | `offline-nested` |

These examples are ChameLab packages under `ChameLab.Plugins/Examples`, using its own API and permission model. The CLI can also import the original five catalog `.plugin.json` files without rewriting their source. Regression fixtures retain those original files, covering source import and the compatibility calls they use. GUI imports accept ZIP packages only.

### CUGUI portable plugins

The CLI importer accepts the version-1 `chameleon-ultra-gui-plugin` envelope with either `json` or `gzip+base64` payloads. It builds a deterministic internal ZIP containing the source, resource map, and an explicit `run` action. Open an installed compatibility tool's Lua editor and export it as a ZIP to share it through the GUI's ZIP import. IDs are stable hashes of the original plugin ID, names remain unchanged, and the reviewed SHA-256 identifies the normalized internal package. Imports remain within ChameLab's 1 MiB file, 2 MiB expanded, 256 KiB per-file, and 128-resource limits; larger upstream files fail explicitly.

The compatibility runtime provides the API calls used by the current default catalog: `chameleon.cards.list`, theme/language `settings.get/options/update`, text/number/boolean/choice `ui.input`, `ui.info/warning/error/snackbar`, `resources.get/require`, dictionary decode/get/list/save/encode, and offline `recovery.nested`. CUGUI theme names and nested field names are converted; dictionary byte arrays and numeric recovery keys retain their upstream shapes. Language options reflect the translations installed in ChameLab. Notifications are written to tool output. App language/theme changes apply after the action completes. Resources are package-owned text, and `require` remains isolated from host files.

Upstream files contain no permission declarations. The imported compatibility tool requests the five non-device capabilities exposed by this adapter: library read/write, settings read/write, and offline recovery. They remain subject to fingerprint review and enabling. This supports the current default catalog, not every upstream device/card/folder API: unsupported calls fail with their API name. Hardware workflows should use the typed ChameLab API until their upstream adapters exist. No raw firmware, filesystem, network, or process access is added to Lua by importing a CUGUI file.

`require("helpers.hex")` loads only `modules/helpers/hex.lua` from this package. Modules are cached for the invocation; cycles are rejected. Package search paths and native modules are unavailable.

Allowed libraries include selected basic functions, math, string, table, bit32, and coroutine. `os`, `io`, `debug`, `package`, dynamic loading, `collectgarbage`, CLR interop, filesystem access, network access, processes, and arbitrary command execution are unavailable.

## Execution and trust

**Enable only plugins whose code and declared permissions you trust.** They execute in ChameLab's process. Capability checks restrict host access; the interpreter is not a process sandbox and cannot enforce a hard per-plugin memory quota. Lua standard-library operations can allocate or compute between instruction hooks. A plugin with `device.write` may change device state; cancellation cannot undo completed writes.

The default limits are 30 seconds, 5 million Lua instructions, 4096 host calls, and 100000 output characters. Instruction hooks check cancellation and call depth, including child coroutines, and periodically yield so the browser can process cancellation. Every asynchronous host operation receives the run's cancellation token. The same cancellation source is cancelled when a limit is reached, so protected Lua calls cannot restore permission to continue host operations.

Only one plugin invocation runs per process. Device plugins acquire the existing connection's exclusive operation gate for their invocation; GUI commands wait until it finishes. Inputs are collected beforehand. The connection is captured once, a dropped link cancels execution, and the plugin never silently switches to a newly connected device. Event handlers, the Lua state, and the exclusive gate are released during cleanup. Completed device writes remain in effect.

Installations, consent, the rollback package, and plugin data live in the host's `plugins` key (`plugins.json` in the standard desktop app-data directory; `chamelab:plugins` in browser localStorage). They are separate from library sync. The registry permits at most 32 installations and 4 MiB of serialized UTF-8 data; platform storage quotas can be lower. Writes replace the complete registry. Concurrent application processes do not coordinate plugin storage writes.

The runtime is pinned to LuaCSharp 0.5.8 and uses explicit host bindings plus source-generated JSON metadata. Desktop, Android, iOS, and browser share this code. Each platform needs its normal release build/publish verification before distribution; local build results are not a promise of store acceptance or runtime validation on every device.
