local H = require("helpers")

local function choose_dictionaries(filter)
    if type(chamelab.ui.select_dictionaries) ~= "function" then
        return nil, { available = false, message = "Update ChameLab to a build with ui.select_dictionaries." }
    end
    H.interactive()
    local selected = chamelab.ui.select_dictionaries({
        title = "Select dictionaries", message = "Choose one or more library dictionaries. The demo reads their summaries.",
        key_length = filter == "any" and nil or tonumber(filter),
    })
    if selected == nil then return nil, H.cancelled() end
    local result = { dictionary_count = #selected, listed_entries = 0, dictionaries = {} }
    for i, dictionary in ipairs(selected) do
        result.listed_entries = result.listed_entries + dictionary.key_count
        if i <= 50 then result.dictionaries[i] = dictionary end
    end
    return result
end

local function play(title, stages)
    H.interactive()
    return chamelab.ui.progress(title, "Playing a built-in fictional trace...", function(report)
        local results = {}
        for i, stage in ipairs(stages) do
            report({ current = i, total = #stages, message = stage.stage .. ": " .. stage.example_result })
            chamelab.log(stage.stage, stage.example_result)
            results[i] = stage
            chamelab.sleep(450)
        end
        return { simulated = true, stages = results }
    end)
end

return {
    dictionaries = function(args)
        local result, unavailable = choose_dictionaries(args.key_length)
        return result or unavailable
    end,

    ["dump-preview"] = function(args)
        local bytes = args.dump
        local rows = {}
        for offset = 1, #bytes, 16 do
            local row = {}
            for i = offset, math.min(offset + 15, #bytes) do row[#row + 1] = bytes[i] end
            rows[#rows + 1] = { offset = string.format("%04X", offset - 1), hex = H.hex(row) }
        end
        chamelab.log("Local dump", #bytes, "bytes in", #rows, "rows")
        return { byte_count = #bytes, row_count = #rows, rows = rows }
    end,

    ["dictionary-preview"] = function(args)
        assert(args.preview_limit >= 1 and args.preview_limit <= 12, "Choose a preview limit between 1 and 12.")
        local selection, unavailable = choose_dictionaries(args.key_length)
        if selection == nil then return unavailable end
        local stages = { { stage = "Prepare preview", example_result = "Selected dictionary summaries loaded" } }
        local reviews = math.min(args.preview_limit, selection.dictionary_count)
        for i = 1, reviews do
            stages[#stages + 1] = { stage = "Review source " .. i,
                example_result = "Contains " .. selection.dictionaries[i].key_count .. " listed entries" }
        end
        stages[#stages + 1] = { stage = "Review fictional verdict", example_result =
            args.outcome == "match" and "Match in the sample trace" or "No match in the sample trace" }
        local result = play("Dictionary check simulation", stages)
        result.selection = selection
        result.preview_limit = args.preview_limit
        result.example_outcome = args.outcome
        return result
    end,

    ["auto-demo"] = function(args)
        local stages = { { stage = "Check inputs", example_result = "Fictional card profile recognized" },
            { stage = "Review dictionary verdict", example_result = "Sample reports no match" } }
        if args.trace == "fallback" then
            stages[#stages + 1] = { stage = "Review fallback verdict", example_result = "Sample reports a match" }
            stages[#stages + 1] = { stage = "Review recorded readback", example_result = "Sample dump available" }
        else
            stages[#stages + 1] = { stage = "Stop", example_result = "Sample has no accepted result" }
        end
        local result = play("Automatic workflow simulation", stages)
        result.scenario = args.trace
        return result
    end,

    ["nonce-demo"] = require("lab")["nonce-lab"],

    ["mfkey32-demo"] = function(args)
        local ready = args.trace == "enough"
        local stages = { { stage = "Collect samples", example_result = ready and "Two fictional events" or "One fictional event" },
            { stage = "Check sample readiness", example_result = ready and "Ready in the sample" or "More sample events needed" } }
        if ready then
            stages[#stages + 1] = { stage = "Display recorded recovery result", example_result = "Example key record A" }
            stages[#stages + 1] = { stage = "Display recorded verification", example_result = "Example record verified" }
        end
        local result = play("MFKey32 workflow simulation", stages)
        result.ready = ready
        result.example_key_record = ready and "Example key record A" or nil
        return result
    end,
}
