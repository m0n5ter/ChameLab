local H = require("helpers")

local function capture(args)
    H.interactive()
    assert(args.capture_seconds >= 5 and args.capture_seconds <= 120, "Capture duration must be 5-120 seconds.")
    local slot = chamelab.ui.select_slot({ sense = "hf", title = "Nonce capture slot" })
    if slot == nil then return nil end
    local uid = H.hex(args.uid)
    if not chamelab.ui.confirm("Replace HF card?",
        "Replace the HF card in slot " .. slot .. " with a blank MFC1K using UID " .. uid
        .. "? The generated card remains in the slot after this action.") then return nil end
    chamelab.ui.progress("Prepare capture", "Uploading the MFC1K image...", function(report)
        chamelab.mifare.prepare_1k(slot, uid)
    end)
    local status = chamelab.ui.collect_nonces({
        timeout_seconds = args.capture_seconds,
        title = "Collect reader authentications",
        message = "Present the Chameleon to your reader repeatedly and remove it between taps.",
    })
    return { slot = slot, uid = uid, nonces = status.nonces, ready_groups = status.ready_groups,
        finished_early = status.finished_early }
end

return {
    ["capture-nonces"] = function(args)
        return capture(args) or H.cancelled()
    end,

    ["recover-mfkey32"] = function(args)
        local result = capture(args)
        if result == nil then return H.cancelled() end
        if result.ready_groups == 0 then
            result.message = "Capture at least two distinct authentications for the same block and key type."
            return result
        end
        result.keys = chamelab.ui.progress("Recover MFKey32 keys", "Processing captured authentications...", function(report)
            return chamelab.mifare.recover()
        end)
        if args.remember and #result.keys > 0 then
            result.saved_records = chamelab.known_keys.remember_mifare(result.uid, result.keys)
        end
        return result
    end,

    ["attack-card"] = function(args)
        H.interactive()
        assert(args.seed_sector >= 0 and args.seed_sector <= 15, "Seed sector must be 0-15.")
        if not chamelab.ui.confirm("Recover MIFARE Classic 1K keys",
            "Place your MIFARE Classic 1K card on the Chameleon's HF antenna and keep it there during recovery.") then
            return H.cancelled()
        end
        local options = { method = args.method }
        if args.use_seed then
            options.seed = { { sector = args.seed_sector, key_type = args.seed_type, key = H.hex(args.seed_key) } }
        end
        return chamelab.ui.progress("MIFARE Classic recovery", "Running " .. args.method .. "...", function(report)
            return chamelab.mifare.attack(options)
        end)
    end,

    ["write-card"] = function()
        H.interactive()
        local card = chamelab.ui.select_card({ title = "Select a card to write" })
        if card == nil then return H.cancelled() end
        chamelab.ui.write_card(card.id)
        return { card_id = card.id, write_dialog_requested = true }
    end,
}
