# MFC1K capture plugin

Connect ChameLab to a Chameleon with MIFARE Classic emulation and detection support. Click **Tools > Add tool > Import file**, import the ZIP, inspect its Tool details and enable it. The package appears as its own **MFC1K: random UID and reader keys** tool in the Tools list. Open that tool and select **Generate and recover with dialogs**.

1. Set the maximum capture duration (5-120 seconds; default 30), then press **Run**.
2. Choose an HF slot from the native picker, which displays the existing cards, then confirm replacing that HF image.
3. A progress panel shows the upload. The nonce collection dialog opens once upload completes.
4. Present the Chameleon to the reader repeatedly, removing it from the RF field between taps. The dialog shows authentications, recoverable groups, distinct exchanges by sector/block/key type, and remaining time.
5. Click **Finish collection** when a recoverable pair is available, or wait for the deadline. A recovery progress panel opens, and successful results appear in **Dictionaries > Known card keys**, under the generated UID, with sector/key-type positions preserved.

The same native dialogs work from the embedded console. In the terminal, questions use prompts and Enter finishes capture once a recoverable pair exists. For unattended operation, use action `capture_batch` with explicit `slot`, `capture_seconds`, and `replace_hf=true` arguments. That action uses the full selected capture duration and requires no dialogs.

The plugin uploads a complete 64-block MFC1K image: 4-byte cryptographically random UID, matching BCC in manufacturer block, SAK 08, ATQA 0400, empty data blocks, default sector trailers, and weak PRNG emulation for capture. It does not create a card-library entry or copy the recovered keys into the generated card's sector trailers.

Each recovered key requires suitable distinct authentications for the same UID, block, and key type. A reader may only attempt one sector/key type. The result includes only keys supported by the captured exchanges, not necessarily all 32 sector keys.

A reader that ignores an unknown UID will not produce recoverable exchanges for the generated card.

The selected HF card is replaced persistently. The slot's LF card is left alone. The previous active slot and device mode, plus the generated card's pre-capture write/detection settings, are restored when execution ends, including cancellation. Cancel stops the entire workflow; it does not start recovery. A failed or interrupted upload can leave a partial HF image, so check the slot before using it afterward.

Permissions:

- `device.read`: query firmware support and captured authentications.
- `device.write`: replace the selected HF image and enable capture.
- `recovery.mfkey32`: use ChameLab's existing key recovery engine.
- `known-keys.write`: merge recovered keys into the normal Known card keys database, rather than an independent plugin dictionary.

The action has a five-minute total execution limit, including dialogs, upload, capture, and recovery. The library database is opened before the first device mutation; unavailable storage fails without replacing a slot. State cleanup runs before exclusive device ownership is released. A lost connection may prevent restoration; reconnect and check device state.

From the repository root, build a package with:

```text
chamelab -c "plugin pack --folder software/chamelab/ChameLab.Plugins/Examples/mfc1k-capture --out mfc1k-capture.zip"
```

The host must include the common dialog API as well as MIFARE capture, recovery, known-key storage, and per-action timeouts. Rebuild or update ChameLab before importing this version.
