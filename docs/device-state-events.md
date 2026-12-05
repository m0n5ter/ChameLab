# Live device state (firmware v2.4.40-cl+)

ChameLab discovers command `1902` through `GET_DEVICE_CAPABILITIES`. Older firmware
keeps its existing request/response behavior. Events are opt-in and use the normal
Chameleon framing and `STATUS_SUCCESS`.

## Commands and payloads

`1902 DEVICE_STATE`: no request data reads a snapshot; one byte `1` subscribes and
returns the initial snapshot, and `0` unsubscribes. Other payloads are rejected.
Subscription belongs to the current transport session and is cleared on USB port
open/close or BLE disconnect. Reconnect requires a new subscription.

`1903 DEVICE_STATE_CHANGED`: unsolicited event, never a response to a request.
It contains the following nine bytes; `1902` replies append eight big-endian
unsigned 32-bit slot revisions, making a 41-byte snapshot.

| Offset | Field |
| --- | --- |
| 0 | Format version, `1` |
| 1 | Active slot, zero-based (0–7) |
| 2 | Mode: `0` emulator, `1` reader |
| 3 | Emulation field active: `0` or `1` |
| 4 | Slot invalidation mask: bit 0 is slot 1 (events only; snapshots use 0) |
| 5–6 | Battery voltage, big-endian millivolts |
| 7 | Battery percentage (0–100) |
| 8 | Battery condition (same codes as command 1043) |
| 9–40 | Snapshot only: eight slot revisions, in slot order |

Revisions are RAM-only, wrap at 32 bits, and reset on reboot. They invalidate a
slot's content and metadata, including successful host mutations, button cloning,
MIFARE Classic normal/Gen1a writes and value transfers, Ultralight/NTAG writes,
counters and authentication-attempt counters. Accepted writes can invalidate even
when bytes are unchanged. Denied/deceived RF writes do not report memory changes.
Changing active slot, mode, field state or battery also emits an event without
requiring a slot revision change.

## Delivery and UI

Changes are coalesced in the main loop. RF callbacks only increment counters;
they never send frames or persist tracking data. A complete event is 19 bytes,
fitting one notification at the minimum BLE MTU. BLE events retry under TX
backpressure; USB events reserve room for a maximum-size command reply. Command
replies and events share an ordered stream and never interleave frame bytes.
Long-running commands can delay delivery until the main loop resumes.

The connection dispatches state replies and events in wire order, separately
from pending RPC completion. DeviceService subscribes once, publishes live state,
and resynchronizes revisions every five seconds when the connection is idle.
Comparing counters by inequality recovers coalesced or missed invalidations.
`chamelab hw state` prints the snapshot and revisions for diagnostics.

The GUI updates battery, mode and active-slot highlighting immediately. Slot
metadata and an editor without pending writes refresh after a short coalescing delay. Memory
reads wait until the RF field is absent and foreground operations finish. They
read the already-active slot without switching other slots. Unsaved edits are
applied automatically after a 300 ms debounce. Writes capture immutable values and
acknowledge only those values, so newer edits remain queued. Navigation flushes the
previous slot before reading the next. All slot transactions use the connection's
exclusive gate, shared with state resynchronization and console commands; state
invalidations wait until pending writes finish.
Automatic writes and background reads do not set the visible busy state. A live
read of the current slot updates the existing editor in place, preserving focus
and unchanged LF rows; an edit version rejects reads overtaken by user changes.
Neither background capture polling nor live refresh reactivates the old slot
after a physical button switch. Saved library cards are not overwritten.
