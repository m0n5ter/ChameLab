return {
    demo = function(args)
        assert(chamelab.ui and chamelab.ui.available, "This example needs an updated ChameLab with an interactive dialog host.")
        if not chamelab.ui.confirm("Plugin dialog demo", "Try the common plugin dialogs? No device is needed.") then
            return { cancelled = true }
        end
        local name = chamelab.ui.input("Your name", "Enter a name for the result.", "ChameLab")
        if name == nil then return { cancelled = true } end
        local choice
        for _, presentation in ipairs({"dropdown", "radio", "pills"}) do
            choice = chamelab.ui.choose("Choose an option: " .. presentation, "These choices come from the Lua plugin.", {
                { id = "first", label = "First option", description = "An example choice." },
                { id = "second", label = "Second option", description = "Another example choice." }
            }, {presentation=presentation, default=args[presentation]})
            if choice == nil then return { cancelled = true } end
        end
        local result = chamelab.ui.progress("Example progress", "Running a short, cancellable operation...", function(report)
            for step = 1, 5 do
                chamelab.sleep(400)
                report({ current = step, total = 5, message = "Step " .. step .. " of 5" })
            end
            return { name = name, choice = choice }
        end)
        chamelab.ui.message("Dialog demo complete", "Hello, " .. name .. ". You chose " .. choice .. ".")
        return result
    end
}
