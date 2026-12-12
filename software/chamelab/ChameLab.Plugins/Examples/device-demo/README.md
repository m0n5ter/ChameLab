# ChameLab Device Demo

Connect a Chameleon to scan ISO 14443-A cards, view device information, and try the HF and LF slot pickers. The **Scan an HF card** action reads public UID, ATQA, SAK, and ATS and restores the previous device mode. **Activate a slot** asks for confirmation before changing the active slot.

**Switch slots on RF taps** uses ChameLab firmware 2.4.40-cl or later with live RF field events and a ChameLab app build with `device.wait_for_tap()`.

1. Enable HF cards in two slots and leave one slot active. Keep the Chameleon connected in emulator mode.
2. Run the action, enter the number of taps, and select the other slot.
3. When prompted, bring the Chameleon into range of your HF reader and remove it. After 850 ms outside the field, the action switches to the other slot. Wait for the next prompt before presenting it again.

The action waits up to 25 seconds per tap and leaves the last selected slot active on completion, timeout, or cancellation. The action changes only the active slot selection.

**Select multiple dictionaries** opens the library picker with checkboxes and a key length filter. The result contains dictionary summaries. **Inspect a local dump** displays offsets and hex rows for pasted bytes or the bundled example. The dictionary check, automatic workflow, nonce, and MFKey32 actions play fictional traces.

## Device workflows

Use these actions with your own cards and readers or equipment you are authorized to test.

- **Collect real reader nonces** asks for a slot, persistently replaces its HF card with a blank MFC1K using the entered UID, and opens the existing nonce collection dialog. Present the Chameleon to the reader repeatedly and remove it between taps. The result reports captured authentications and recoverable groups. This capture belongs to the current invocation.
- **Capture and recover MFKey32 keys** performs capture and key recovery in one invocation. At least two distinct exchanges for the same UID, block, and key type are required. It returns the actual sector/key-type/key records and optionally merges them into Known card keys. Reader traffic determines which keys can be recovered.
- **Run a MIFARE Classic 1K attack** uses the shared recovery engine for Auto, Darkside, Nested, Static nested, Hardnested, and Static encrypted nested. Put the physical card on the Chameleon's HF antenna. Auto starts with built-in keys and selects applicable methods. Enable the seed fields for methods requiring a known key. Seed keys are authenticated before use. Available methods depend on firmware, card PRNG, and the host recovery engine. Results contain confirmed key records and a completeness flag.
- **Open the card writing dialog** selects a saved library card, completes the plugin, and opens the shared writing dialog over the current tool with that card loaded. Choose target settings and press Write there. This action works in the GUI, including Tools > Console. Terminal hosts report that the GUI is required.

Capture cleanup restores the previous active slot, device mode, and capture settings. The generated HF image remains in its selected slot. Reader attacks restore the previous device mode, including after cancellation. Recovered keys returned by reader attacks remain in the action result.

The package requests `recovery.mfkey32`, `recovery.device`, and `known-keys.write` in addition to its device and library permissions. Reinstall the updated package and review these permissions before enabling it.

Use a ChameLab build with `device.scan_hf()` and `ui.select_dictionaries()`. From the repository root, package the example with the ChameLab CLI:

```text
chamelab -c "plugin pack --folder software/chamelab/ChameLab.Plugins/Examples/device-demo --out device-demo.zip"
```

Open **Tools > Add tool > Import ZIP**, select `device-demo.zip`, and review the permissions before enabling it. If `chamelab.api-demo.device` is already installed, use **Tool details > Update tool**.

The icon is Lucide [nfc](https://lucide.dev/icons/nfc), downloaded from revision bc3f40176b3c9a1a1a926652a1c4de414d8d6356 and recolored. Its license is included in [ICON-LICENSE.txt](ICON-LICENSE.txt).
