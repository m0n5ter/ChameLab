local H = require("helpers")

local function choose_page(title, values)
    local page = 1
    while true do
        local options = {}
        local start = (page - 1) * 60 + 1
        for i = start, math.min(start + 59, #values) do
            options[#options + 1] = { id = tostring(i), label = values[i].label }
        end
        if page > 1 then options[#options + 1] = { id = "previous", label = "Previous page" } end
        if start + 59 < #values then options[#options + 1] = { id = "next", label = "Next page" } end
        local selected = chamelab.ui.choose(title, "Page " .. page, options)
        if selected == nil then return nil end
        if selected == "next" then page = page + 1
        elseif selected == "previous" then page = page - 1
        else return values[tonumber(selected)].value end
    end
end

return {
    ["read-one-block"] = function(args)
        H.interactive()
        assert(args.block >= 0 and args.block <= 63, "Block must be 0-63.")
        if not chamelab.ui.confirm("Read one MIFARE Classic 1K block",
            "Place the card on the HF antenna. Read block " .. args.block .. " using the supplied Key " .. args.key_type .. "?") then
            return H.cancelled()
        end
        local result = chamelab.ui.progress("Read block " .. args.block, "Authenticating and reading 16 bytes...", function(report)
            return chamelab.mifare.read_block(args.block, args.key_type, H.hex(args.key))
        end)
        chamelab.log("UID", result.uid, "Block", result.block, result.hex)
        return result
    end,

    ["read-with-dictionary-key"] = function(args)
        H.interactive()
        local selected = chamelab.ui.select_dictionaries({ title = "Select known-key sources", key_length = 6 })
        if selected == nil then return H.cancelled() end
        local sources = {}
        for _, summary in ipairs(selected) do
            if summary.key_count <= 4096 then
                sources[#sources + 1] = { label = summary.name, value = summary.id }
            end
        end
        if #sources == 0 then
            return { message = "Choose dictionaries with at most 4096 entries each to use the dictionary read API." }
        end
        local source_id = #sources == 1 and sources[1].value or choose_page("Choose the dictionary to read", sources)
        if source_id == nil then return H.cancelled() end
        local dictionary = chamelab.dictionaries.get(source_id)
        if dictionary == nil then return { message = "The selected dictionary is no longer available." } end
        local keys, seen = {}, {}
        for _, hex in ipairs(dictionary.keys) do
            if #hex == 12 and not seen[hex] then
                seen[hex] = true
                keys[#keys + 1] = { label = hex, value = hex }
            end
        end
        if #keys == 0 then return { message = "This dictionary contains no 6-byte keys." } end
        local values = {}
        local count = args.key_mode == "common" and 1 or 16
        for index = 1, count do
            local title = count == 1 and "Choose the known key for all sectors" or "Choose the known key for sector " .. (index - 1)
            local hex = choose_page(title, keys)
            if hex == nil then return H.cancelled() end
            for _, byte in ipairs(chamelab.bytes.from_hex(hex)) do values[#values + 1] = byte end
        end
        local result = require("read")({ key_mode = args.key_mode, key_type = args.key_type,
            key = values, sector_keys = values })
        result.dictionary_id = source_id
        return result
    end,
}
