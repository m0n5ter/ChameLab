# Compact HF record v1

HF slot records use a portable representation. Firmware also reads older raw
structures and converts them on their next save. Firmware predating this format
cannot read compact records. Export a device backup before downgrading and restore
it with a client and firmware version supporting the backup's contents.

All multi-byte integers are big-endian. FDS adds a 12-byte record header and
zero-pads the data to a multiple of four bytes. Decoders accept up to three zero
padding bytes and reject additional data, invalid sizes and unknown flags.

| Field | Bytes |
| --- | --- |
| Magic and format version | `C8 01` |
| HF tag type | 2 |
| Flags | 1 |
| UID length | 1, value 4, 7 or 10 |
| ATQA | 2, preserving the existing byte order |
| SAK | 1 |
| UID | UID length |
| ATS length | 1 |
| ATS | ATS length |

For slot configuration v11, the configuration and nonce fields below remain in
the portable layout for compatibility. New Classic records use normal write mode,
weak PRNG and a zero nonce in these fields. New Ultralight / NTAG records clear
the emulator flags. The firmware applies the slot settings when loading a card.
Existing records retain their original bytes until card data changes. See
[HF emulator settings](card-profiles.md#hf-emulator-settings).

## Classic payload

Four configuration bytes, four static nonce bytes, an eight-byte sector bitmap,
optional 16-byte block zero, then the sectors selected by the bitmap in ascending
sector order. Bitmap bit zero corresponds to sector zero. Sectors 0-31 have 64
bytes each and sectors 32-39 have 256 bytes each. Type determines the sector count.

Configuration bytes are write mode, flags, reserved2 and reserved3. Configuration
flag bits 0-4 correspond to memory anticollision, Gen1a, detection, Gen2 and field
reset. Bits 5-6 hold the PRNG mode. Bit 7 is reserved and must be zero. Static nonce
bytes retain their existing network byte order. Legacy shifted nonce records are
normalized before encoding.

Missing sectors contain zero data blocks and trailers
`FFFFFFFFFFFFFF078069FFFFFFFFFFFF`. Block zero defaults to sixteen zero bytes.
Header flag bit zero indicates that only block zero differs in sector zero.
Combining this flag with sector bitmap bit zero is invalid.

## Ultralight and NTAG payload

Four configuration bytes, an eight-byte chunk bitmap and the selected chunks in
ascending order. Each chunk holds four pages (16 bytes). The final chunk stores
only the bytes belonging to the type. Emulator counter, version and signature
pages are included.

The first configuration byte holds UID magic in bit 0, write mode in bits 1-3,
detection in bit 4 and reserved bits in bits 5-7. Bytes 1-2 hold reserved2 and
reserved3. Byte 3 must be zero.

Missing chunks use the frozen v1 defaults implemented by `hf_compact_defaults`
and `HfCompactCodec.DefaultMemory`. These preserve the existing factory memory,
configuration pages, Ultralight-C key bytes and version extension pages. A future
change to factory defaults must preserve the v1 decoder's baseline.

## ISO14443-4 payload

One response count byte (0-12), followed by that many entries. Each entry contains
one command length byte, the command, one response length byte and the response.
Commands have at most 16 bytes and responses at most 253 bytes. Unused entries
of the in-memory table are reconstructed as zeros.

## SEOS payload

Four length-prefixed byte strings in order: data (at most 255 bytes), OID (32),
data tag (2) and diversifier (16). Each length occupies one byte. They are followed
by hash algorithm and encryption algorithm bytes, then three 16-byte keys in the
order authkey, privenc, privmac. The codec preserves these bytes without modifying
the cryptographic implementation.

## Verification and size accounting

The C and C# codecs share `firmware/tests/fixtures/hf_compact_v1.txt`. Host checks
also exercise every memory type with full and sparse payloads, maximum ATS length,
truncated data and invalid padding. The storage adapter is tested against the
actual firmware structures using `-fshort-enums` with address and undefined
behavior sanitizers, including full response tables, maximum SEOS field sizes,
failed writes and legacy records.

`EstimateFlashBytes(HfCompactCard)` takes the complete persistent profile.
`StorageBudgetCalculator` includes the word-aligned FDS record headers, record
size limits and peak usage while new and previous committed records coexist.
Its uncertain result reflects fragmentation, reservations and optional headroom.
Final allocation success is determined by the firmware.
