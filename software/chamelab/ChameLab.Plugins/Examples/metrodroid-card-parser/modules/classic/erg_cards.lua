-- ERG / Videlli / Vix MIFARE Classic deployments:
-- 1. Manly Fast Ferry (Sydney, Australia)
-- 2. Metrocard (Christchurch, New Zealand)
-- 3. Generic ERG fallback
local bitutil = require("core.bitutil")
local erg = require("core.erg")

local manly_fast_ferry = {
    id = "manly_fast_ferry",
    can_parse = function(card)
        if not erg.has_signature(card) then
            return false
        end
        local meta = erg.get_metadata(card)
        return meta ~= nil and meta.agency_id == 0x0227
    end,
    parse = function(card)
        return erg.parse(card, {
            title = "Manly Fast Ferry",
            subtitle = "Sydney, Australia",
            currency = "AUD",
            default_mode = "ferry",
        })
    end,
}

local chc_metrocard = {
    id = "chc_metrocard",
    can_parse = function(card)
        if not erg.has_signature(card) then
            return false
        end
        local meta = erg.get_metadata(card)
        return meta ~= nil and meta.agency_id == 0x0136
    end,
    parse = function(card)
        return erg.parse(card, {
            title = "Metrocard",
            subtitle = "Christchurch, New Zealand",
            currency = "NZD",
            default_mode = "bus",
            format_serial = function(serial_bytes)
                return tostring(bitutil.u32_be(serial_bytes, 0))
            end,
        })
    end,
}

local erg_generic = {
    id = "erg_generic",
    can_parse = function(card)
        return erg.has_signature(card)
    end,
    parse = function(card)
        return erg.parse(card, {
            title = "ERG Transit Card",
            subtitle = "ERG / Vix System",
            currency = "XXX",
        })
    end,
}

return { manly_fast_ferry, chc_metrocard, erg_generic }
