local function random_uid()
    local bytes
    repeat bytes = chamelab.bytes.random(4) until bytes[1] ~= 0x88
    return chamelab.bytes.to_hex(bytes)
end

local function validate_duration(seconds)
    assert(seconds >= 5 and seconds <= 120, "Choose a capture duration from 5 to 120 seconds.")
end

local function recover_and_save(uid, slot, status)
    assert(status.ready_groups > 0,
        "No recoverable pair was captured. Present the Chameleon to the reader at least twice during collection.")
    local keys = chamelab.mifare.recover()
    assert(#keys > 0, "No keys matched the captured exchanges. Capture more reader authentications and try again.")
    local saved = chamelab.known_keys.remember_mifare(uid, keys)
    chamelab.log("Saved " .. saved .. " recovered key records for UID " .. uid .. " to Known card keys.")
    return { uid = uid, slot = slot, nonces = status.nonces, saved_records = saved, keys = keys }
end

return {
    capture = function(args)
        assert(chamelab.ui and chamelab.ui.available, "This action needs plugin dialogs. Update ChameLab or use capture_batch in a noninteractive host.")
        validate_duration(args.capture_seconds)
        local slot = chamelab.ui.select_slot({ sense = "hf" })
        if slot == nil then return { cancelled = true } end
        local uid = random_uid()
        if not chamelab.ui.confirm("Replace HF card?",
            "Replace the HF card in slot " .. slot .. " with a blank MFC1K, UID " .. uid
                .. "? The LF card is kept. The generated HF card remains in this slot after capture.") then
            return { cancelled = true }
        end

        chamelab.ui.progress("Upload MFC1K", "Uploading UID " .. uid .. " to slot " .. slot .. "...", function(report)
            chamelab.mifare.prepare_1k(slot, uid)
        end)
        local status = chamelab.ui.collect_nonces({ timeout_seconds = args.capture_seconds })
        return chamelab.ui.progress("Recover and save keys", "Calculating keys from captured reader authentications...", function(report)
            return recover_and_save(uid, slot, status)
        end)
    end,

    -- No interactive UI: arguments describe the complete operation for scripts and redirected terminals.
    capture_batch = function(args)
        assert(args.slot >= 1 and args.slot <= 8, "Choose a slot from 1 to 8.")
        validate_duration(args.capture_seconds)
        assert(args.replace_hf, "Set replace_hf to true to replace the selected HF card.")
        local uid = random_uid()
        chamelab.log("Uploading UID " .. uid .. " to HF slot " .. args.slot .. "...")
        chamelab.mifare.prepare_1k(args.slot, uid)
        chamelab.log("Present the Chameleon to the reader repeatedly, removing it from the RF field between taps.")
        local deadline = chamelab.elapsed_ms() + args.capture_seconds * 1000
        local status
        repeat
            status = chamelab.mifare.poll()
            chamelab.log(status.nonces .. " authentications, " .. status.ready_groups .. " recoverable groups.")
            local remaining = deadline - chamelab.elapsed_ms()
            if remaining > 0 then chamelab.sleep(math.min(1000, remaining)) end
        until chamelab.elapsed_ms() >= deadline
        status = chamelab.mifare.poll()
        return recover_and_save(uid, args.slot, status)
    end
}
