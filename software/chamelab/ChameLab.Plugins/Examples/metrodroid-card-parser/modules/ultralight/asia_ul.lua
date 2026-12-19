-- Asia MIFARE Ultralight cards:
-- 1. Bangkok MRT Ultralight (Thailand)
local bitutil = require("core.bitutil")
local cardlib = require("core.card")

local mrt_ul = {
    id = "mrt_ul",
    can_parse = function(card)
        local p3 = cardlib.get_page(card, 3)
        if not p3 then return false end
        return bitutil.u32_be(p3, 0) == 0x204F2400
    end,
    parse = function(card)
        local p15 = cardlib.get_page(card, 15)
        local serial = nil
        if p15 then
            local sn = bitutil.u32_be(p15, 0)
            serial = "0001 " .. bitutil.group_string(bitutil.zero_pad(sn, 12), " ", 4, 4, 4)
        end
        return {
            title = "MRT Ultralight",
            subtitle = "Bangkok, Thailand",
            card_number = serial,
            warnings = { "Remaining pages on MRT Ultralight tokens are password-protected." },
        }
    end,
}

return { mrt_ul }
