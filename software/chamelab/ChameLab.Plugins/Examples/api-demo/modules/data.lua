local H = require("helpers")

return {
    library = function()
        local cards = chamelab.library.cards()
        local dictionaries = chamelab.dictionaries.list()
        for i = 1, math.min(#cards, 10) do
            chamelab.log("Card", cards[i].name, cards[i].folder, cards[i].uid, cards[i].tag, cards[i].has_data)
        end
        for i = 1, math.min(#dictionaries, 10) do
            chamelab.log("Dictionary", dictionaries[i].name, dictionaries[i].key_count, dictionaries[i].key_length)
        end
        return { card_count = #cards, dictionary_count = #dictionaries,
            first_card_names = H.name_list(cards), first_dictionary_names = H.name_list(dictionaries) }
    end,

    dictionary = function(args)
        H.interactive()
        local decoded = chamelab.dictionaries.decode("FFFFFFFFFFFF\nA0A1A2A3A4A5\nD3F7D3F7D3F7", args.name)
        chamelab.log("Decoded in memory", decoded.name, #decoded.keys)
        local summary = chamelab.ui.select_dictionary({ title = "Read a dictionary", key_length = 6,
            message = "Choose an existing dictionary to read its keys, or cancel." })
        local existing
        if summary and summary.key_count <= 4096 then
            existing = chamelab.dictionaries.get(summary.id)
            chamelab.log("Existing dictionary key count", existing and #existing.keys or 0)
        elseif summary and type(chamelab.dictionaries.get_keys) == "function" then
            local keys = chamelab.dictionaries.get_keys(summary.id, 0, 100)
            existing = { keys = keys }
            chamelab.log("Read first", #keys, "of", summary.key_count, "dictionary keys.")
        elseif summary then
            chamelab.log("Selected dictionary has", summary.key_count, "keys; dictionary.get is limited to 4096. Skipping its key contents.")
        end
        local id
        if chamelab.ui.confirm("Create a demo dictionary?",
            "Save a NEW dictionary named '" .. args.name .. "' with three example keys? Existing dictionaries are kept.") then
            id = chamelab.dictionaries.save(decoded)
            local stored = chamelab.dictionaries.get(id)
            assert(stored and #stored.keys == 3, "The new dictionary could not be read back.")
        end
        return { decoded = decoded, created_dictionary_id = id or "Not created",
            selected_dictionary_name = summary and summary.name or "No selection",
            selected_dictionary_key_count = summary and summary.key_count or 0,
            selected_dictionary_contents_read = existing ~= nil }
    end,

    settings = function()
        H.interactive()
        local theme = chamelab.settings.get("theme")
        local language = chamelab.settings.get("language")
        local languages = chamelab.settings.languages()
        local operation = chamelab.ui.choose("Preferences", "Current theme: " .. theme .. ". Language: " .. language,
            { {id="inspect",label="Inspect only"}, {id="theme",label="Change theme"}, {id="language",label="Change language"} },
            { presentation = "pills", default = "inspect" })
        local chosen
        if operation == "theme" then
            chosen = chamelab.ui.choose("Theme", "Applied after this action completes.",
                { {id="Default",label="System"}, {id="Light",label="Light"}, {id="Dark",label="Dark"} },
                { presentation = "pills", default = theme })
        elseif operation == "language" then
            local options = {}
            local default = "system"
            for _, item in ipairs(languages) do
                local id = item.code == "" and "system" or item.code
                if item.code == language then default = id end
                options[#options + 1] = { id = id, label = item.name }
            end
            chosen = chamelab.ui.choose("Language", "Applied after this action completes.", options,
                { presentation = "dropdown", default = default })
        end
        if chosen and chamelab.ui.confirm("Apply preference?", "Set " .. operation .. " to " .. chosen .. "?") then
            chamelab.settings.set(operation, chosen == "system" and "" or chosen)
        end
        return { theme = chamelab.settings.get("theme"), language = chamelab.settings.get("language"), languages = languages }
    end,

}
