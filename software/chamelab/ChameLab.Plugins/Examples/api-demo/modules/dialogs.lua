local H = require("helpers")
local choices = {
    { id = "first", label = "First option", description = "The initial choice." },
    { id = "second", label = "Second option", description = "A different value." },
    { id = "third", label = "Third option", description = "Longer labels wrap using the existing controls." },
}

return {
    dialogs = function()
        H.interactive()
        chamelab.ui.message("Message", "This is ui.message. Acknowledge it to continue.")
        local confirmed = chamelab.ui.confirm("Confirmation", "Choose OK or Cancel. Both answers are included in the result.")
        local text = chamelab.ui.input("Text input", "Enter a message, or cancel this question.", "Hello from the API demo")
        local result = { confirmed = confirmed, text = text or "Question cancelled", choices = {} }
        for _, presentation in ipairs({"dropdown", "radio", "pills"}) do
            local selected = chamelab.ui.choose("Choice: " .. presentation,
                "These are the same values, shown using " .. presentation .. ".", choices,
                { presentation = presentation, default = "second" })
            result.choices[presentation] = selected or "Question cancelled"
        end
        return result
    end,

    progress = function(args)
        H.interactive()
        assert(args.steps >= 1 and args.steps <= 100, "Steps must be 1-100.")
        assert(args.step_ms >= 0 and args.step_ms <= 1000, "Step delay must be 0-1000 ms.")
        local started = chamelab.elapsed_ms()
        return chamelab.ui.progress("Progress demo", "Starting...", function(report)
            report({ message = "Indeterminate progress: no current/total values." })
            chamelab.sleep(700)
            for i = 0, args.steps do
                report({ message = "Determinate progress: step " .. i .. " of " .. args.steps,
                    current = i, total = args.steps })
                chamelab.sleep(args.step_ms)
            end
            return { callback_result = "Returned through ui.progress", elapsed_ms = chamelab.elapsed_ms() - started }
        end)
    end,

    pickers = function()
        H.interactive()
        local card = chamelab.ui.select_card({ title = "Choose any saved card", message = "Search, browse folders, or cancel." })
        local dictionary = chamelab.ui.select_dictionary({ title = "Choose a key dictionary", message = "Single selection using the existing dictionary selector." })
        local card_folder = type(chamelab.ui.select_card_folder) == "function" and chamelab.ui.select_card_folder({ title = "Choose a card folder", message = "Nested and empty folders are choices. No folder returns an empty string." })
        local dictionary_folder = type(chamelab.ui.select_dictionary_folder) == "function" and chamelab.ui.select_dictionary_folder({ title = "Choose a dictionary folder", message = "This picker reads dictionary folders, separately from card folders." })
        return {
            card = card or { cancelled = true }, dictionary = dictionary or { cancelled = true },
            card_folder = card_folder or { cancelled = card_folder == nil, available = card_folder ~= false },
            dictionary_folder = dictionary_folder or { cancelled = dictionary_folder == nil, available = dictionary_folder ~= false },
        }
    end,
}
