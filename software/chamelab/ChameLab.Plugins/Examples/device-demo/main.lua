local H = require("helpers")

local actions = {
    ["auto-read-mifare"] = require("auto-read"),
    ["read-mifare1k"] = require("read"),
    ["scan-hf"] = require("scan"),
    ["switch-slots-on-tap"] = require("tap"),
    ["device-info"] = function()
        local info = chamelab.device.info()
        local capabilities = chamelab.device.capabilities()
        local active = chamelab.device.active_slot()
        chamelab.log("Device", info.model, info.firmware, info.git, info.mode)
        chamelab.log("Active slot", active, "Supported commands", #capabilities)
        return { device = info, capabilities = capabilities, active_slot = active }
    end,

    ["slot-pickers"] = function()
        H.interactive()
        local hf = chamelab.ui.select_slot({ sense = "hf", title = "HF slot picker", message = "Shows HF names and card types. Selecting here does not activate or overwrite a slot." })
        local lf = chamelab.ui.select_slot({ sense = "lf", title = "LF slot picker", message = "The same slot picker using LF names and card types." })
        return { hf = hf or "Cancelled", lf = lf or "Cancelled", active_slot = chamelab.device.active_slot() }
    end,

    ["activate-slot"] = function(args)
        H.interactive()
        local before = chamelab.device.active_slot()
        local slot = chamelab.ui.select_slot({ sense = "hf", title = "Select a slot to activate" })
        if slot == nil then return H.cancelled() end
        local detail = args.restore and " The previous active slot will be restored on normal completion." or " It will remain active."
        if not chamelab.ui.confirm("Activate slot?", "Activate slot " .. slot .. "?" .. detail) then return H.cancelled() end
        chamelab.device.set_active_slot(slot)
        local selected = chamelab.device.active_slot()
        if args.restore then chamelab.device.set_active_slot(before) end
        return { previous = before, selected = selected, active_after = chamelab.device.active_slot(), restored = args.restore }
    end,

}

for name, action in pairs(require("workflow")) do actions[name] = action end
for name, action in pairs(require("device")) do actions[name] = action end
for name, action in pairs(require("read-examples")) do actions[name] = action end
for name, action in pairs(require("slots")) do actions[name] = action end
return actions
