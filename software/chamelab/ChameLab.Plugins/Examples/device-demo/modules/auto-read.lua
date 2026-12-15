local H = require("helpers")

return function(args)
    H.interactive()
    if type(chamelab.mifare.auto_read) ~= "function" then
        return { available = false, message = "Update ChameLab to a build with mifare.auto_read()." }
    end

    assert(args.selected_sector >= 0 and args.selected_sector <= 39, "Selected start sector must be 0-39.")
    assert(args.seed_sector >= 0 and args.seed_sector <= 39, "Seed sector must be 0-39.")

    local dictionary_ids, dictionary_names = {}, {}
    if args.select_dictionaries then
        local available = chamelab.dictionaries.list()
        local has_mfc_dict = false
        for _, d in ipairs(available) do
            if d.key_length == 6 and d.key_count > 0 then
                has_mfc_dict = true
                break
            end
        end
        if has_mfc_dict then
            local selected = chamelab.ui.select_dictionaries({
                title = "Select key dictionaries",
                message = "Choose one or more 6-byte dictionaries for Auto recovery.",
                key_length = 6,
            })
            if selected == nil then return H.cancelled() end
            for i, dict in ipairs(selected) do
                dictionary_ids[i] = dict.id
                dictionary_names[i] = string.format("%s (%d)", dict.name, dict.key_count)
            end
        else
            chamelab.log("No 6-byte dictionaries with keys found in library; continuing with selected key sources.")
        end
    end

    local source_parts = {}
    if args.use_known_keys then source_parts[#source_parts + 1] = "Known card keys" end
    if args.use_builtin_keys then source_parts[#source_parts + 1] = "Built-in keys" end
    if #dictionary_names > 0 then
        source_parts[#source_parts + 1] = #dictionary_names .. " selected dictionar" .. (#dictionary_names == 1 and "y" or "ies")
    end
    if args.use_seed then
        source_parts[#source_parts + 1] = string.format("Seed S%d Key %s", args.seed_sector, args.seed_type)
    end
    local sources_summary = #source_parts > 0 and table.concat(source_parts, ", ") or "none (attack only)"
    local start_label = args.start_sector == "selected"
        and ("sector " .. args.selected_sector)
        or "sector 0"

    if not chamelab.ui.confirm("Auto-read MIFARE Classic",
        "Place a MIFARE Classic card (Mini, 1K, 2K, or 4K) on the HF antenna and keep it there.\n\n"
        .. "Sources: " .. sources_summary .. "\n"
        .. "Search: " .. args.search_method .. ", start " .. start_label .. ", order " .. args.sector_order) then
        return H.cancelled()
    end

    local options = {
        dictionary_ids = dictionary_ids,
        use_known_keys = args.use_known_keys,
        use_builtin_keys = args.use_builtin_keys,
        search_method = args.search_method,
        start = args.start_sector,
        selected_sector = args.selected_sector,
        order = args.sector_order,
        remember_keys = args.remember_keys,
        save_card = args.save_card,
    }
    if args.use_seed then
        options.seed = {
            { sector = args.seed_sector, key_type = args.seed_type, key = H.hex(args.seed_key) }
        }
    end

    chamelab.log("Starting Auto read", "Sources:", sources_summary)
    if #dictionary_names > 0 then
        chamelab.log("Dictionaries:", table.concat(dictionary_names, ", "))
    end
    chamelab.log("Search options:", args.search_method, "start=" .. start_label, "order=" .. args.sector_order)

    local result = chamelab.ui.progress("Auto-read MIFARE Classic", "Recovering keys and reading card dump...", function()
        return chamelab.mifare.auto_read(options)
    end)

    chamelab.log(string.format("Card: %s | UID %s | ATQA %s | SAK %s | %d sectors, %d blocks",
        result.type, result.uid, result.atqa, result.sak, result.sectors, result.block_count))

    local sector_keys = {}
    for s = 0, result.sectors - 1 do sector_keys[s] = {} end
    for _, k in ipairs(result.keys) do
        sector_keys[k.sector][k.key_type] = k.key
    end
    for s = 0, result.sectors - 1 do
        local row = sector_keys[s]
        chamelab.log(string.format("Sector %02d: A=%s  B=%s", s, row.A or "------------", row.B or "------------"))
    end

    for _, row in ipairs(result.blocks) do
        chamelab.log(string.format("Block %03d (S%02d): %s", row.block, row.sector, row.read and row.hex or "[unreadable]"))
    end

    chamelab.log(string.format("Keys found: %d/%d | Blocks read: %d/%d | Complete: %s",
        result.key_count, result.sectors * 2, result.blocks_read, result.block_count, tostring(result.complete)))
    if result.saved_records ~= nil then
        chamelab.log("Saved to Known card keys:", result.saved_records)
    end
    if result.card_id ~= nil then
        chamelab.log("Saved to Card library:", result.card_name, "(" .. result.card_id .. ")")
    end
    if result.message ~= nil then
        chamelab.log(result.message)
    end

    result.dictionaries = dictionary_names
    result.search = {
        method = args.search_method,
        start = args.start_sector,
        selected_sector = args.selected_sector,
        order = args.sector_order,
    }
    return result
end
