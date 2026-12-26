# MIFARE Classic Auto recovery

Use key recovery only to analyze your own cards or within an explicitly authorized assessment.
See [Authorized use](authorized-use.md).

The CLI command `hf mf autopwn` uses the same automatic recovery planner as the
UI's **Auto** button. It supplies the built-in factory dictionary and an optional
`-k` / `--key` candidate; the candidate is confirmed on the card before reuse.
Method choices, sector/key details and checking progress appear in the console.
After recovery it reads accessible blocks without repeating the dictionary pass.
It saves `<UID>.key`, `<UID>.dic` and `<UID>.bin` even when interrupted, retaining
confirmed keys and blocks already read. Unread blocks and unknown binary key
entries are zero-filled; the `.dic` file contains only confirmed keys. Incomplete
recovery returns a failure status, and cancellation returns status 130.

CLI search options correspond to the UI's search settings: `--method single-key`,
`all-sectors` (default), or `one-sector`; `--start-sector N` (zero-based, default
0); and `--sector-order sequential` (default) or `random`. The start sector must
exist on the scanned card and remains first in either order. Sequential order
wraps around the card; random order shuffles the remaining sectors. Options are
chosen per invocation, including when running in Tools → Console.

Every key-check request is limited to **8 authentication checks over USB/TCP**
or **32 over BLE**, in every search mode. A check is one candidate key against
one sector and key type (A or B). The limit applies to dictionary searches,
key propagation and attack-candidate verification, including global SEN passes.
In **All sectors** mode, the requested sector order is retained across requests;
the key count and sector mask are split so their product stays within the limit.
Only the pairs in the current request are reported as checking. Stop drains that
request and retains its keys before ending; it does not start the next request.

Auto replans after every confirmed key. It never infers that the next key will
take as long as the preceding one. The current order is:

1. If enabled, confirm saved full-UID keys, preferring their last known sector and key type.
2. Read accessible B keys with A and probe missing pairs with confirmed seed keys.
3. Try four supported SEN backdoors, require two matching captures, and test the
   selected dictionaries against that evidence locally before any heavy recovery.
4. If a confirmed seed permits Nested, Static nested or Hardnested, use that
   family after key propagation and local dictionary matching. Otherwise run
   the SEN candidate pipeline from Proxmark3: prepare all missing A/B lists,
   intersect their seed sets, order paired seed buckets, prioritize repeated keys
   across sectors, and batch-check global reuse candidates. Choose the remaining
   path by the first candidate with a unique paired seed match, with list length
   breaking ties. A confirmed key reduces its paired list and is checked in other
   sectors when estimated reuse savings justify the check. Auto stops global verification after the first
   successful firmware batch, propagates its keys and reselects the family.
   If no seeded family is available, it continues the untested SEN tail.
   An unsuccessful list is exhausted, without widening it.
5. Use the cached PRNG profile to select Nested, Static nested or Hardnested.
   If a `0x64/0x65` backdoor authenticated during SEN probing on a card whose
   nested nonces are not static (such as FM11RF08) and the PRNG is Weak, Auto
   uses that backdoor key directly to seed Nested before falling back to Darkside.
   Without a seed, use applicable Darkside, then search the selected dictionaries
   until a seed appears. Ordinary-key SEN collection is a fallback after an
   applicable seeded family, rather than a prerequisite for running it.
6. After two inconclusive Nested attempts, discard its calibration and move to
   Hardnested when available. Explicit nonce-target refusals are tracked separately.
   Finish with the selected dictionaries for pairs still unresolved, then resume
   deferred SEN using its retained captures, candidate lists and rejection ledger.

Once recovery has produced a key, Auto measures the time spent spreading it,
the number of missing pairs checked and the number of additional keys found.
It compares estimated reuse cost with the time saved by the expected matches,
using measured successful recovery time for the active Nested, Static nested,
Hardnested or SEN method. A new family calibrates its own reuse rate.
Cheap checks and evidence-backed SEN candidate matches
remain useful. Expensive speculative checks are deferred while recovery succeeds;
unresolved targets still have access to the confirmed keys during fallback.
Darkside provides one seed in Auto, after which the selected recovery family
supplies the timing estimate for its remaining targets.

SEN keeps all sector lists available for cross-sector ranking on every platform.
The cross-sector reuse pass checks up to 8000 keys; the duplicate-priority pass
is skipped if it exceeds 8000 keys, matching Proxmark3. Candidate generation,
dictionary evidence matching and paired ordering run in the recovery engine
(a Web Worker in browsers). All inferred keys still require RF confirmation.
The same pipeline serves manual SEN and Auto. Manual SEN does not read the UID
database or add factory dictionaries. Auto uses only the selected dictionaries
and honors the `Known card keys` setting. Manual SEN completes its own pipeline;
only Auto yields to another recovery family. Global SEN verification reports
the number of checked candidates and the total.

The reference is Proxmark3's
[`cmdhfmfsen.c`](https://github.com/RfidResearchGroup/proxmark3/blob/c7b80e1bc89ed03983832f93b1d2b5f980c8bc9b/client/src/cmdhfmfsen.c)
(GPLv3). `Reference/generate_sen_vectors.py` extracts the original C functions to
generate synthetic vectors for candidate membership, exact order and path cost.
`SenReferenceTests` compares the managed/worker request format against these vectors.
These priorities do not prove a globally shortest route for every card.

The session is attached to the scanned dump and client connection. Scan probing,
dictionary checks, propagation and automatic attacks share confirmed rejections.
Each rejected key uses one sector bit mask, rather than up to 80 separate hash
entries for that key, keeping large dictionary sessions compact.
No failed radio exchange rejects a candidate. Interrupted firmware commands are
drained; successful keys from their replies are retained before honoring Stop.
SEN captures and pending candidate lists survive Stop within the same session.
During dictionary searches and sector attacks, **Skip sector** appears beside
**Stop** in both recovery panels. It cancels the current sector's local calculation
and skips both remaining key types for the rest of that run, including Auto's
reuse and fallback stages. Confirmed keys are kept. An in-flight firmware command
finishes and its keys are retained before continuing; later batches exclude the
skipped sector. A new run can try the sector again.
Rescanning or reconnecting clears transient evidence. The persistent UID database
keeps confirmed keys and their positions through an optional `sectors` field in
the existing version-2 JSON format. Older backups without that field still work.

## Static nested nonce offsets

Static nested keeps the original nonce offset and candidate result when both
captures agree, trying the alternative offset only if no consistent key was
found. The offset pairs are 160/320 and 161/321; the known seed's key type only
orders these guesses. A physical card can return `009080A2`
through one sector/key and `01200145` through another, and still require
161/321 for the latter capture. Assigning one offset from the nonce or seed
type alone can therefore discard the correct key after Auto propagates a
new seed. Both captures must explain the same key at the same offset pair;
single-sample candidates are not retained.

## Passive inspection and Darkside

Scanning and the read/write recovery panels inspect PRNG and reuse cached results;
they do not execute Darkside to decide which buttons to offer. The firmware's
Darkside command performs a full parity sweep, not a quick capability query. A
weak PRNG offers Darkside as an attempt until a definitive result (`NotSendingNack`
or `Fixed`) rules it out. Recovery runs the first Darkside round directly with
`syncMax = 15` and reuses its capture instead of running a separate low-tolerance
probe pass. A transient nonce-synchronization failure (`CantFixNt`) is reported
separately and is not cached as non-vulnerable. Auto limits this seed attempt to
one target instead of probing every sector.

Darkside captures drain their reply before honoring Stop, keeping a cancelled
request's late response out of the next collection. The host waits up to 120s:
a valid full sweep, or confirming the absence of NACK, can exceed the former 60s
timeout. Firmware 2.3.18-cl bounds the whole collection (including resync attempts)
at 90s and returns a protocol result. Partial NACK collection reports its Darkside
status separately from the transport status. Synthetic firmware tests cover a
successful 74-second sweep, resync limits, partial NACK and RTC rollover.

## Normal-key SEN collection (2900, legacy 2023)

Firmware 2.3.16-cl advertises `DATA_CMD_MF1_ENC_NESTED_WITH_KEY` (2900; legacy 2023 on older ChameLab firmware) on reader
devices. The request is 10 bytes: `key[6], sector_count, starting_sector,
known_block, known_type`. The type is 0x60 or 0x61. Sector count is 1..40 and the
starting sector must be smaller. The host currently requests all sectors from zero.

On success the response is the authentication UID (4 bytes, big endian), then
14 bytes per sector: A and B each have `nonce_upper16[2], parity_errors[1],
encrypted_nonce[4]`. This is the same record format as command 2014. The device
calibrates the distance from a decrypted known-key nested nonce to the following
first-auth nonce and rewinds following nonces by that distance. The host checks
the physical full UID and requires a second matching capture for every missing
key before using the evidence. The inferred calibration nonce must also explain
the known seed key. Timing instability falls back to other methods.
Existing firmware continues to support the backdoor path through 2014/2015.

Firmware 2.3.17-cl collects from each sector's first block, matching Proxmark3.
For Classic 1K, the host also attempts a separate confirmed capture of the hidden
FM11RF08S sector 32 (`sector_count=33, starting_sector=32`) at block 128.
Its B candidates use ascending key order, and its recovered keys participate in
reuse and pair reduction without creating a sector outside the normal card dump.
On older firmware or cards without this extra sector, a rejected optional capture
does not invalidate the normal-sector evidence. Full FM11RF08S collection requires
2.3.19-cl. Versions before 2.3.17 addressed trailer 143 instead of block 128;
2.3.17/2.3.18 collected block 128 correctly but command 2014 copied the reply from
`sector_data[0]` rather than `sector_data[starting_sector]`. A separate hidden-sector
request could therefore contain stale sector-zero evidence even across two
matching replies. Firmware 2.3.19 fixes the reply slice, initializes the buffer,
and rejects invalid sector ranges before touching the reader.
The host skips optional hidden-sector range captures on identified firmware older
than 2.3.19 rather than accepting those replies as genuine sector-32 evidence.

The fallback follows the normal-key branch of Proxmark3's
[`MifareAcquireStaticEncryptedNonces`](https://github.com/RfidResearchGroup/proxmark3/blob/c7b80e1bc89ed03983832f93b1d2b5f980c8bc9b/armsrc/mifarecmd.c#L1290)
(GPLv3). Host protocol, ordering, cancellation and synthetic cryptographic
evidence are covered by tests. RF timing and behavior on physical RF08S variants
still require hardware validation.

Run the firmware's synthetic RF peer with `python3 firmware/tests/test_mifare_recovery.py`
(GCC required). It executes the production collection and checking loops with
the firmware's Crypto1/PRNG code, covering nonce rewind, all 40 sectors, partial
sector ranges, readable zero B and error propagation. It also executes the actual
2014/2900 command handlers and checks the UID, response length, A/B nonce and
ciphertext for ranges `0..15`, `1..2`, sector 32 and `32..39`. Add
`--check-range-regression` to verify that restoring the old sector-zero copy makes
the protocol test fail. The browser worker harness
also checks the offline dictionary operation against reference SEN candidates.
