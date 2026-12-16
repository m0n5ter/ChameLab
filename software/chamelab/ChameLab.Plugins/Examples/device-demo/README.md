# ChameLab Device Demo

Connect a Chameleon to scan ISO 14443-A cards, view device information, and try the HF and LF slot pickers. The **Scan an HF card** action reads public UID, ATQA, SAK, and ATS and restores the previous device mode. **Activate a slot** asks for confirmation before changing the active slot.

**Switch slots on RF taps** uses ChameLab firmware 2.4.40-cl or later with live RF field events and a ChameLab app build with `device.wait_for_tap()`.

1. Enable HF cards in two slots and leave one slot active. Keep the Chameleon connected in emulator mode.
2. Run the action, enter the number of taps, and select the other slot.
3. When prompted, bring the Chameleon into range of your HF reader and remove it. After 850 ms outside the field, the action switches to the other slot. Wait for the next prompt before presenting it again.

The action waits up to 25 seconds per tap and leaves the last selected slot active on completion, timeout, or cancellation. The action changes only the active slot selection.

**Select multiple dictionaries** opens the library picker with checkboxes and a key length filter. The result contains dictionary summaries. **Inspect a local dump** displays offsets and hex rows for pasted bytes or the bundled example. The dictionary check, automatic workflow, nonce, and MFKey32 actions play fictional traces.

## Device workflows

**Load a saved HF/LF card by ID without pickers** uploads a library card using only the card ID and slot number entered in the form. The card's type determines which side is replaced. IDs are available to Lua through `library.cards()`; no card or slot picker is required by the upload API.

**Generate and load an HF card without pickers** builds all 64 MFC1K blocks in Lua memory with a random UID, matching manufacturer block, default trailers, and a demo message in block 1, then directly replaces the entered slot's HF side. **Generate and load LF cards without pickers** builds random EM410x cards in memory and uploads either one card or a two-card list with the chosen switching mode. These actions use the form's slot number and open no dialogs. Generated cards are not saved in the library. The API also accepts explicit full dumps (`data_hex`) or block/page arrays (`data`) for HF cards.

**Load a library card into a slot** chooses HF or LF, opens the existing card and slot pickers, and asks before replacing that side. Loading one LF card replaces any previous LF list. Enable **Activate the slot in emulator mode** to begin emulating immediately; otherwise the previous active slot and mode are preserved.

**Clear the HF or LF side of a slot** selects a slot and confirms removal. Clearing LF removes its primary card and all additional cycling cards. The other frequency is preserved.

**Load multiple LF cards into a slot** selects 1-8 LF library cards in switching order using the existing picker. The first card becomes the primary card. Choose **Each tap** to switch with each reader field, or **In the field** to cycle while the field is present. The latter uses 1-10 bursts per card and 0-3000 ms of silence in 100 ms steps. The action checks firmware support before replacing the slot. All three slot actions persist their changes, including when the demo's activation option is disabled. They require a build with `device.load_card()`, `device.clear_slot()`, and `device.load_lf_cards()`.

**Auto-read MIFARE Classic dump** mirrors ChameLab's Auto mode for Mini, 1K, 2K, and 4K cards. Choose whether to include Known card keys, built-in default keys, and multiple 6-byte library dictionaries (via the multi-selection dictionary picker, with no 4096-entry limit), configure key search options (search method, start sector, and sector order) plus an optional seed key, then run automatic recovery and read every readable block into a complete dump (with recovered keys filled into sector trailers). Optionally save recovered keys to Known card keys or save the card to the Card library. Requires `mifare.auto_read()`.

**Read one MIFARE Classic 1K block** takes a block number 0-63, Key A or B, and a known 6-byte key. It returns the 16 bytes read, with UID and block metadata. Requires `mifare.read_block()`.

**Read MIFARE 1K with chosen dictionary keys** opens the multi-selection dictionary picker, lets you choose one source and explicitly assign a common key or one key per sector, and reads the card. Key menus use pages of 60 entries. Dictionary reads support up to 4096 entries per source. Authentication or access failures appear in the dump result.

**Read a complete MIFARE Classic 1K dump** reads 64 blocks of 16 bytes using known keys. Choose Key A or Key B, then supply a common 6-byte key or 96 bytes containing one 6-byte key per sector, starting at sector 0. Keep the card on the HF antenna during reading. Output contains numbered block rows and `blocks_read`. A complete read returns `complete=true` and a 2048-character `dump_hex` containing the 1024 card-returned bytes. Authentication or access failures are reported per block and omit `dump_hex`. Sector trailer key fields retain the card's masking, so reading all blocks does not reveal masked keys. The previous device mode is restored on completion or cancellation. Requires a build with `mifare.read_1k()`.

Use these actions with your own cards and readers or equipment you are authorized to test.

- **Collect real reader nonces** asks for a slot, persistently replaces its HF card with a blank MFC1K using the entered UID, and opens the existing nonce collection dialog. Present the Chameleon to the reader repeatedly and remove it between taps. The result reports captured authentications and recoverable groups. This capture belongs to the current invocation.
- **Capture and recover MFKey32 keys** performs capture and key recovery in one invocation. At least two distinct exchanges for the same UID, block, and key type are required. It returns the actual sector/key-type/key records and optionally merges them into Known card keys. Reader traffic determines which keys can be recovered.
- **Run a MIFARE Classic 1K attack** uses the shared recovery engine for Auto, Darkside, Nested, Static nested, Hardnested, and Static encrypted nested. Put the physical card on the Chameleon's HF antenna. Auto starts with built-in keys and selects applicable methods. Enable the seed fields for methods requiring a known key. Seed keys are authenticated before use. Available methods depend on firmware, card PRNG, and the host recovery engine. Results contain confirmed key records and a completeness flag.
- **Open the card writing dialog** selects a saved library card, completes the plugin, and opens the shared writing dialog over the current tool with that card loaded. Choose target settings and press Write there. This action works in the GUI, including Tools > Console. Terminal hosts report that the GUI is required.

Capture cleanup restores the previous active slot, device mode, and capture settings. The generated HF image remains in its selected slot. Reader attacks restore the previous device mode, including after cancellation. Recovered keys returned by reader attacks remain in the action result.

The package requests `library.write`, `recovery.mfkey32`, `recovery.device`, and `known-keys.write` in addition to its device and library-read permissions. Reinstall the updated package and review these permissions before enabling it.

Use a ChameLab build with `device.scan_hf()` and `ui.select_dictionaries()`. From the repository root, package the example with the ChameLab CLI:

```text
chamelab -c "plugin pack --folder software/chamelab/ChameLab.Plugins/Examples/device-demo --out device-demo.zip"
```

Open **Tools > Add tool > Import ZIP**, select `device-demo.zip`, and review the permissions before enabling it. If `chamelab.api-demo.device` is already installed, use **Tool details > Update tool**.

The icon is Lucide [nfc](https://lucide.dev/icons/nfc), downloaded from revision bc3f40176b3c9a1a1a926652a1c4de414d8d6356 and recolored. Its license is included in [ICON-LICENSE.txt](ICON-LICENSE.txt).
