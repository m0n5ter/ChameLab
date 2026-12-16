local H = require("helpers")

return {
    ["load-slot-card-by-id"] = function(args)
        assert(args.card_id ~= "", "Enter an existing library card ID.")
        chamelab.device.load_card(args.slot, args.card_id, { activate = args.activate })
        return { slot = args.slot, card_id = args.card_id, activated = args.activate }
    end,

    ["generate-hf-slot-card"] = function(args)
        local uid = chamelab.bytes.random(4)
        if uid[1] == 0x88 then uid[1] = 0x04 end
        local card = { tag = "Mifare1024", uid = H.hex(uid), name = "Lua generated MFC1K", data = {} }
        for block = 0, 63 do
            card.data[block + 1] = block % 4 == 3 and "FFFFFFFFFFFFFF078069FFFFFFFFFFFF" or string.rep("00", 16)
        end
        local bcc = bit32.bxor(uid[1], uid[2], uid[3], uid[4])
        card.data[1] = card.uid .. string.format("%02X", bcc) .. "080400" .. string.rep("00", 8)
        -- Lua index 2 is card block 1. Custom contents remain entirely in memory until upload.
        card.data[2] = "4368616D654C6162204C75612064656D6F"
        -- Omitting data/data_hex instead builds factory-blank memory automatically.
        chamelab.device.load_card(args.slot, card, { activate = args.activate })
        return { slot = args.slot, uid = card.uid, tag = card.tag, saved_to_library = false }
    end,

    ["generate-lf-slot-cards"] = function(args)
        local cards = {
            { tag = "Em410x", uid = H.hex(chamelab.bytes.random(5)), name = "Lua LF first" },
            { tag = "Em410x", uid = H.hex(chamelab.bytes.random(5)), name = "Lua LF second" },
        }
        if args.multiple then
            chamelab.device.load_lf_cards(args.slot, cards, { mode = args.mode, activate = args.activate })
        else
            chamelab.device.load_card(args.slot, cards[1], { activate = args.activate })
        end
        return { slot = args.slot, first_uid = cards[1].uid, second_uid = cards[2].uid,
            card_count = args.multiple and 2 or 1, mode = args.mode, saved_to_library = false }
    end,

    ["load-slot-card"] = function(args)
        H.interactive()
        local card = chamelab.ui.select_card({ sense = args.sense, title = "Select a card to emulate" })
        if card == nil then return H.cancelled() end
        local slot = chamelab.ui.select_slot({ sense = args.sense, title = "Select the destination slot" })
        if slot == nil then return H.cancelled() end
        if not chamelab.ui.confirm("Load card into slot?",
            "Replace the " .. string.upper(args.sense) .. " card in slot " .. slot .. " with " .. card.name .. "?") then
            return H.cancelled()
        end
        chamelab.ui.progress("Uploading card", "Writing the selected library card to the device...", function()
            chamelab.device.load_card(slot, card.id, { activate = args.activate })
        end)
        return { slot = slot, card_id = card.id, name = card.name, activated = args.activate }
    end,

    ["clear-slot-side"] = function(args)
        H.interactive()
        local slot = chamelab.ui.select_slot({ sense = args.sense, title = "Select the slot to clear" })
        if slot == nil then return H.cancelled() end
        if not chamelab.ui.confirm("Clear slot side?",
            "Remove the " .. string.upper(args.sense) .. " card from slot " .. slot .. "? Clearing LF also removes its card list.") then
            return H.cancelled()
        end
        chamelab.device.clear_slot(slot, args.sense)
        return { slot = slot, cleared = args.sense }
    end,

    ["load-lf-list"] = function(args)
        H.interactive()
        assert(args.count >= 1 and args.count <= 8, "Choose between 1 and 8 LF cards.")
        assert(args.bursts >= 1 and args.bursts <= 10, "Bursts must be between 1 and 10.")
        assert(args.gap_ms >= 0 and args.gap_ms <= 3000 and args.gap_ms % 100 == 0,
            "Silence must be 0-3000 ms in steps of 100 ms.")
        local ids, names = {}, {}
        for i = 1, args.count do
            local card = chamelab.ui.select_card({ sense = "lf", title = "LF card " .. i .. " of " .. args.count,
                message = "Select cards in switching order. The first card becomes the slot's primary card." })
            if card == nil then return H.cancelled() end
            ids[i], names[i] = card.id, card.name
        end
        local slot = chamelab.ui.select_slot({ sense = "lf", title = "Select the destination LF slot" })
        if slot == nil then return H.cancelled() end
        if not chamelab.ui.confirm("Replace LF list?", "Replace slot " .. slot .. " with: " .. table.concat(names, ", ")
            .. ". Switching mode: " .. args.mode .. ".") then return H.cancelled() end
        chamelab.ui.progress("Uploading LF cards", "Writing the ordered LF list and switching settings...", function()
            chamelab.device.load_lf_cards(slot, ids, { mode = args.mode, bursts = args.bursts,
                gap_ms = args.gap_ms, activate = args.activate })
        end)
        return { slot = slot, cards = names, mode = args.mode, activated = args.activate }
    end,
}
