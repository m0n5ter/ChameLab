# Stored HF and LF profiles

Firmware `2.4.47-cl.dev.5` adds persistent multi-card HF and LF profile lists in each
of the eight slots without the legacy eight-card ceiling. HF and LF lists are
independent and support three switching modes:

- **Each tap (`0`)**: advances to the next card on each reader field presentation
  (HF advances on field loss after reader frame activity; LF advances on field appearance).
- **In the field (`1`)**: cycles automatically while the reader's field remains present
  with configurable timing (HF dwell `0.1-10.0 s` + silence `0.0-3.0 s`; LF `1-10` bursts
  + silence `0.0-3.0 s`).
- **Manual (`2`)**: always emulates the selected card; reader activity never advances it.

The selected index and switching settings are persisted in flash (v2 root). Automatic
runtime positions for both HF and LF are retained across System OFF in `.noinit` RAM
(16-bit indexes, no 8-card `GPREGRET` cap). Existing legacy LF lists keep their previous
behavior until converted on first edit, migrating their cards, frequencies, mode, and timing.

Lists use 16-bit counts and indexes instead of the legacy eight-card limit. Actual
capacity depends on free FDS space, card contents and the temporary space needed
for an atomic save. The application checks capabilities, rather than version text.

## GUI and CLI

The slot editor shows one card list per band. HF and LF share the unified card-list
layout: colored card rows, drag reorder, and the selected card's Add, Emulate (when a
band has multiple cards), Edit, Save/Copy, Update/Compare and Delete actions. When a
band holds more than one card on supported firmware, a three-mode `Switch cards`
selector (`Each tap`, `In the field`, `Manual`) and timing controls appear below the list.
On supported firmware, both bands use paginated storage from their first list edit,
including LF slots that still have legacy records. Opening the editor only reads
existing data. The first LF list edit transfers all legacy cards, their order,
frequencies, current index, and cycle mode/timing into the atomic native list.
List edits and mode changes save automatically; dragging saves after the drop. Mode-only
updates use `4921`/`5922` directly without rewriting card pages. Pending list changes
show their memory estimate and can be retried if saving fails. Navigation also attempts
to save pending edits; a failed save keeps the editor open with its pending data.

Each HF row shows its complete encoded record size including the FDS header and
alignment. An LF row occupies 22 payload bytes within a shared page. The memory
estimate also includes changed pages, root metadata, records being replaced and
temporary storage. Unchanged pages and existing HF records are reused. A proven
shortage blocks GUI saving; uncertain estimates still rely on the firmware result.
Storage statistics are refreshed before saving and after device updates.

CLI commands are shared with the GUI console. Slot arguments are 1-based; profile
indexes are 0-based. `*` marks the selected profile in text output.

```text
hw storage
hf profiles get --slot 1 --json
hf profiles add --slot 1 --file card.json
hf profiles add --slot 1 --file profile.bin --compact
hf profiles move --slot 1 --index 2 --to 0
hf profiles select --slot 1 --index 0
hf profiles mode --slot 1 --mode field --dwell 1.5 --silence 0.3
hf profiles remove --slot 1 --index 2
hf profiles export --slot 1 --file hf-profiles.json
hf profiles import --slot 2 --file hf-profiles.json
hf profiles clear --slot 2
lf profiles get --slot 1
lf profiles add --slot 1 --file card.json --freq 125
lf profiles frequency --slot 1 --index 0 --freq 134.2
lf profiles select --slot 1 --index 0
lf profiles mode --slot 1 --mode tap
```

LF also supports `move`, `remove`, `clear`, `export` and `import`. Omitting `--slot`
uses the active slot. `add` accepts a library CardSave JSON; HF `--compact` accepts
one complete compact HF binary record. List export files have format
`chamelab-card-profiles`, version 1, band `hf` or `lf`, a selected index and cards.
HF entries contain base64 compact records; LF entries contain type, ID and frequency.
Import replaces the list after validating it. Nonempty imports enable that band.

Open in Cards exports the library model: card memory, UID/anticollision data and
Ultralight metadata. Use profile export or device backup to retain the complete
emulator configuration, ISO14443-4 responses and SEOS application data.

## HF emulator settings

Slot configuration v11 stores separate settings for MIFARE Classic and Ultralight / NTAG.
Every card in a family uses the same settings, including after automatic switching.
A settings change only updates the slot configuration. It leaves the card keys,
dumps, metadata, selection and switching mode intact. Ultralight version, signature
and counters remain card data.

On upgrade, the firmware reads the persisted selection first. For each remaining
family it uses the first matching card in list order. This also applies to old list
imports. The v10 header, flags, colors and tag types retain their layout. The
migration appends eight bytes per slot and does not rewrite the card records.
If the flash update fails, the original records remain available for another attempt.

The two-byte request `[slot0, 1]` to `4904` returns the settings of both families,
even when neither is selected. The response contains eight bytes in order.

| Offset | Field |
| --- | --- |
| 0 | Presence mask, bit 0 for Classic and bit 1 for Ultralight / NTAG |
| 1 | Classic write mode |
| 2 | Classic flags, using the compact HF v1 layout |
| 3 | Ultralight / NTAG flags, using the compact HF v1 layout |
| 4-7 | Classic static nonce, big endian |

The one-byte request retains its selected-card response. Older firmware rejects
the two-byte request with a parameter error. The client then uses the legacy
per-card settings. Existing masked slot setters apply to the corresponding
family. The slot save command persists the changes.

HF list exports include an optional `emulator` object with `mf1` and `mf0` settings.
Backups and slot copies retain these settings alongside the card records.

## Backups and compatibility

Device backup version 2 includes every HF record, every LF entry and both selected
indexes. Slot copying uses the same complete models. Version 1 backups remain
readable. Restoring nonempty profile lists to firmware without the corresponding
selection capability fails before any device data is changed. It never silently
truncates a list to a single card or eight cards.

Backup restoration processes bands and slots in order. Each list commit is atomic;
the entire eight-slot restore is not a single transaction. On an error, already
confirmed lists remain restored and the failing list retains its previous root.

With old firmware, the existing single HF card and legacy LF editor/commands remain
available through the same card sections. With new firmware, old clients can
read the selected card. Legacy LF mutations and type/factory reset commands for a
profile-managed band return NotImplemented, protecting the complete list. Explicit
deletion of a slot band removes its list. Legacy HF memory/configuration commands
continue to address the selected HF card.

Raw legacy HF records are read and converted to the portable compact format on the
next save. Saving a new list first commits all metadata, then reclaims obsolete
legacy and profile records. Downgraded firmware cannot interpret profile roots or
the new compact format. Export a complete backup before a firmware downgrade;
flashing older firmware alone is not a reverse migration.

## Persistence and failure behavior

Per-slot file IDs remain `0x1100 + slot0`. Key 1 is legacy LF, key 2 is legacy/base HF,
key 3 is the HF list root, and key 4 is the LF list root. Managed HF records and index
pages use keys `0x0010..0x3fff`; LF pages use `0x4000..0x7fff`.

All numbers in roots, pages and command payloads are big-endian. A version 3 root
(version 1 12-byte roots remain readable as `Each tap` with default timing; version 2
16-byte roots remain readable without metadata pages):

| Offset | Bytes | Meaning |
| --- | --- | --- |
| 0 | 1 | `0x50` |
| 1 | 1 | Version 3 (or 2 when no metadata pages are attached) |
| 2 | 1 | Sense: 1 LF, 2 HF |
| 3 | 1 | Switching mode: 0 Each tap, 1 In the field, 2 Manual |
| 4 | 2 | Card count |
| 6 | 2 | Selected index; zero for an empty list |
| 8 | 4 | Revision |
| 12 | 1 | Primary timing: HF dwell (`1-100`, x100 ms) or LF bursts (`1-10`) |
| 13 | 1 | Silence between cards (`0-30`, x100 ms) |
| 14 | 1 | Flags (`0x01` = metadata page keys follow data page keys) |
| 15 | 1 | Reserved zero |
| 16 | `2 * ceil(count / 32)` | Immutable data page record keys |
| `16 + 2 * pages` | `2 * pages` (when flag `0x01`) | Immutable metadata page record keys (`0` = none) |

Each metadata page packs up to 32 variable-length records:
`flags:u8 (bit 0 = has 16-byte GUID, bit 1 = has 3-byte RGB color), [guid:16], [rgb:3], nameLen:u8 (0-32), nameUtf8[nameLen]`.
When a card has a stored GUID, ChameLab identifies it strictly by `Id == guid` without
content/UID fallback, showing the name and color stored on the Chameleon if the card is absent
from the local library. Cards missing or having an invalid GUID are assigned a new GUID.
When a slot band uses Card LED color mode (`1908`/`1909`), the firmware displays the active
card's stored metadata color on the slot LED (falling back to the slot's static color or default
band color when no metadata color is present).

Each page contains up to 32 entries. HF entries are two-byte record keys pointing
to [complete compact records](hf-compact-record.md). LF entries are 22 bytes:
`type:u16, id:16 bytes zero-padded, frequencyHz:u32`. LF frequencies in native lists
are canonical nonzero values in `100000..160000`. FDS pads payloads to four bytes
and adds a 12-byte record header.

Only one upload/list transaction is staged at a time. Upload HF records first, then
write list pages in order. Existing committed pages may be reused when identical.
The final page request writes the new root using the SDK's atomic FDS record update.
Until the root succeeds the previous complete list remains authoritative. The root
revision increments on commit or explicit selection. Stale revisions return
StateConflict (`0x6d`); flash exhaustion returns FlashFull (`0x6c`). Matching repeated
chunks and a repeated final page can be retried. Other out-of-order chunks fail.

After commit, unreachable records are deleted. Discard reclaims an abandoned
transaction immediately. The Core client discards staging before a new write and
attempts discard on failure. After reboot, deferred cleanup runs outside RF activity.
Referenced legacy HF key 2 is retained until removed from the list; obsolete legacy
LF key 1 is reclaimed only after its replacement root is committed. No automatic
garbage cleanup discards a valid committed list when a root/page is malformed.

FDS CRC settings are unchanged. The compact decoder validates structure and bounds;
these formats do not add an end-to-end checksum. Host tests inject failures at each
write boundary and enforce flash capacity/open-record accounting. Actual power-cut,
RF timing and USB/BLE checks on physical Ultra and Lite remain hardware acceptance
checks.

## Wire commands

Wire slot numbers (`slot0`) are 0-based. These commands use status Success (`0x68`)
on success. All payload sizes fit the existing 4096-byte frame limit.

| Command | ID | Request | Response |
| --- | --- | --- | --- |
| DiscardProfileStaging | 1905 | `slot0:u8, sense:u8` | Empty |
| SetSlotColorMode | 1908 | `slot0:u8, sense:u8, mode:u8, rgb:3` | Empty |
| GetAllSlotColorModes | 1909 | Empty | 16 bytes (8 slots x HF/LF mode) |
| HfGetSlotProfiles | 4914 | `slot0:u8, start:u16, max:u8` | List page below |
| HfSetSlotProfiles | 4915 | List write below | Empty |
| HfReadProfile | 4916 | `slot0:u8, key:u16, offset:u16, length:u16` | `total:u16, bytes` |
| HfWriteProfile | 4917 | `slot0:u8, key:u16, total:u16, offset:u16, bytes` | `key:u16` |
| HfGetProfilePosition | 4918 | `slot0:u8` | Position below |
| HfGetProfilesSummary | 4919 | Empty | Eight 11-byte summaries below |
| HfSelectProfile | 4920 | `slot0:u8, revision:u32, index:u16` | Empty |
| HfSetProfileMode | 4921 | `slot0:u8, revision:u32, mode:u8, dwell:u8, silence:u8` | Empty |
| HfGetProfileMode | 4922 | `slot0:u8` | `mode:u8, dwell:u8, silence:u8, revision:u32` |
| HfGetProfileMeta | 4923 | `slot0:u8, start:u16, max:u8` | `revision:u32, count:u16, start:u16, returned:u8, packed` |
| HfSetProfileMeta | 4924 | `slot0:u8, revision:u32, total:u16, start:u16, entries:u8, packed` | Empty |
| LfGetSlotProfiles | 5918 | Same as HF get | List page below |
| LfSetSlotProfiles | 5919 | List write below | Empty |
| LfGetProfilePosition | 5920 | `slot0:u8` | Position below |
| LfSelectProfile | 5921 | Same as HF select | Empty |
| LfSetProfileMode | 5922 | `slot0:u8, revision:u32, mode:u8, bursts:u8, silence:u8` | Empty |
| LfGetProfileMode | 5923 | `slot0:u8` | `mode:u8, bursts:u8, silence:u8, revision:u32` |
| LfGetProfileMeta | 5924 | Same as HF get meta | Same as HF get meta |
| LfSetProfileMeta | 5925 | Same as HF set meta | Empty |

List read header (12 bytes):
`revision:u32, count:u16, selected:u16, start:u16, mode:u8, returned:u8`.
Mode `0` exposes the legacy primary card; `0x02` is a stored `Manual` list, `0x10` is a
stored `Each tap` list, and `0x11` is a stored `In the field` list. `max`
is 1-32. Every returned entry is 22 bytes. LF uses the page entry format above.
HF summaries are `key:u16, type:u16, uidLength:u8, uid:10 zero-padded bytes,
atqa:2 bytes, sak:u8, flashBytes:u32`.

List write header (12 bytes):
`slot0:u8, expectedRevision:u32, total:u16, selected:u16, start:u16, entries:u8`.
It is followed by HF keys (2 bytes each) or LF entries (22 bytes each). `start`
must be a multiple of 32; every page is full except the final page. Empty lists
use total/selected/start/entries all zero. Position is
`activeIndex:u16, count:u16, emulating:u8, revision:u32` (reporting the live
runtime cycle index in automatic modes, or `selected` in manual mode).

Each 11-byte HF slot summary is
`count:u16, mode:u8, timingPrimary:u8, timingSilence:u8, activeIndex:u16, flashBytes:u32`.
Use the list page mode (`4914`) to detect whether that slot still uses legacy storage.

The slot editor reads the profile pages and metadata before loading the selected
card. It uses each summary's flash size minus the 12-byte FDS header to request
the exact length. Other cards are read on selection. Reordering existing cards
only requires their keys.

HF upload key zero allocates a new immutable record; subsequent chunks supply the
returned key. Total encoded length is at most 4416 bytes. Read length zero queries
the padded stored size; positive reads return up to 4094 bytes. The Core client
uses 1024-byte chunks in both directions. Mutations pause sensing and refuse an
active RF exchange. List reads also save pending card edits before constructing a
snapshot; direct HF chunk reads access committed flash data.

## Validation recorded on 2026-12-19

- Ultra and Lite application builds completed with separate output directories.
- Desktop Release built with zero warnings and errors.
- 146 targeted .NET tests passed: profile protocol/editor, compact codec, storage
  budget/statistics, backups, slot autosave/matching, legacy LF and localization.
- Three CLI tests passed, including offline help for all 158 commands and complete
  large-list import/export, selection and flash-failure scenarios.
- Profile-store, compact-record and compact-storage C harnesses passed under
  ASAN/UBSAN. The profile-store harness is included in firmware CI.
- The source language audit and Git whitespace checks passed.
- Physical Ultra/Lite acceptance checks described above have not been performed.
