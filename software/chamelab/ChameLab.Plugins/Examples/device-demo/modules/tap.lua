local H = require("helpers")

return function(args)
    if type(chamelab.device.wait_for_tap) ~= "function" then
        return { available = false, message = "This action requires a ChameLab build with device.wait_for_tap." }
    end
    H.interactive()
    assert(args.taps >= 1 and args.taps <= 8, "Choose a tap count between 1 and 8.")

    local original = chamelab.device.active_slot()
    local alternate = chamelab.ui.select_slot({
        sense = "hf",
        title = "Select the alternate slot",
        message = "Start with an enabled HF card in the active slot and select another slot with an enabled HF card.",
    })
    if alternate == nil then return H.cancelled() end
    assert(alternate ~= original, "Select a slot other than the active slot.")

    local timeout = 25
    return chamelab.ui.progress("Switch slots on tap", "Keep the Chameleon connected in emulator mode.", function(report)
        local active = original
        local activated = {}
        local timed_out = false
        for i = 1, args.taps do
            local next_slot = active == original and alternate or original
            report({ current = i - 1, total = args.taps,
                message = "Slot " .. active .. " is active. Present the Chameleon to your HF reader and remove it to activate slot "
                    .. next_slot .. " (" .. timeout .. " seconds)." })

            if not chamelab.device.wait_for_tap(timeout) then
                timed_out = true
                chamelab.log("Timed out waiting for tap", i)
                break
            end
            chamelab.device.set_active_slot(next_slot)
            active = chamelab.device.active_slot()
            assert(active == next_slot, "The Chameleon did not activate the requested slot.")
            activated[i] = active
            chamelab.log("Tap", i, "activated slot", active)
        end
        return { initial_slot = original, alternate_slot = alternate, active_slot = active,
            completed_taps = #activated, activated_slots = activated, timed_out = timed_out }
    end)
end
