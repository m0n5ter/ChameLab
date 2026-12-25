-- Europe MIFARE DESFire cards: HSL, IstanbulKart, Leap, Tampere, Intercard, TPF
-- Ported from Metrodroid (revision b910c180, GPL-3.0-or-later).
local bitutil = require("core.bitutil")
local currency = require("core.currency")
local desfire = require("core.desfire")
local time = require("core.time")

local hsl = {
    id = "hsl_desfire",
    can_parse = function(card)
        return desfire.has_any_app(card, { "1120EF", "1420EF" })
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)
        local aid = desfire.has_app(card, "1120EF") and "1120EF" or "1420EF"

        local serial = nil
        local f1 = desfire.get_file_bytes(card, aid, 0x01)
        if f1 and #f1 >= 10 then
            serial = bitutil.to_hex(bitutil.slice(f1, 1, 9))
        end

        local balances = {}
        local f2 = desfire.get_file_bytes(card, aid, 0x02)
        if f2 and #f2 >= 3 then
            local cents = bitutil.get_bits_be(f2, 0, 20)
            balances[#balances + 1] = {
                label = "Stored Value",
                value = currency.format(cents, "EUR"),
            }
        end

        local fields = {}
        if aid == "1420EF" then
            fields[#fields + 1] = { label = "Generation", value = "HSL v2 (1420EF)" }
        end

        return {
            title = "HSL / Matkakortti",
            subtitle = "Helsinki, Finland",
            card_number = serial,
            balances = balances,
            fields = fields,
            warnings = warnings,
        }
    end,
}

local istanbulkart = {
    id = "istanbulkart_desfire",
    can_parse = function(card)
        return desfire.has_app(card, "422201")
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)
        local serial = nil
        local f2 = desfire.get_file_bytes(card, "422201", 0x02)
        if f2 and #f2 >= 8 then
            local raw = bitutil.to_hex(bitutil.slice(f2, 0, 8))
            serial = string.sub(raw, 1, 4) .. " " .. string.sub(raw, 5, 8) .. " " .. string.sub(raw, 9, 12) .. " " .. string.sub(raw, 13, 16)
        end
        local fields = {}
        if card.uid and #card.uid > 0 then
            fields[#fields + 1] = { label = "Secondary Card Number", value = string.upper(card.uid) }
        end
        fields[#fields + 1] = { label = "Note", value = "Only card numbers are readable without operator keys." }
        return {
            title = "IstanbulKart",
            subtitle = "Istanbul, Turkey",
            card_number = serial,
            fields = fields,
            warnings = warnings,
        }
    end,
}

local leap = {
    id = "leap_desfire",
    can_parse = function(card)
        return desfire.has_app(card, "AF1122")
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)
        local f2 = desfire.get_file_bytes(card, "AF1122", 0x02)
        local serial = f2 and #f2 >= 4 and string.format("%.0f", bitutil.u32_be(f2, 0)) or nil
        return {
            title = "TFI Leap Card",
            subtitle = "Ireland",
            card_number = serial,
            fields = { { label = "Note", value = "Full balance and history require operator authentication." } },
            warnings = warnings,
        }
    end,
}

local tampere = {
    id = "tampere_desfire",
    can_parse = function(card)
        return desfire.has_app(card, "121EF0")
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)
        local balances = {}
        local val = desfire.get_file_value(card, "121EF0", 0x04)
        if val ~= nil then
            balances[#balances + 1] = {
                label = "Balance",
                value = currency.format(val, "EUR"),
            }
        end
        return {
            title = "Tampere Nysse",
            subtitle = "Tampere, Finland",
            card_number = card.uid and #card.uid > 0 and card.uid or nil,
            balances = balances,
            warnings = warnings,
        }
    end,
}

local intercard = {
    id = "intercard_desfire",
    can_parse = function(card)
        return desfire.has_app(card, "5F8415")
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)
        local balances = {}
        local val = desfire.get_file_value(card, "5F8415", 0x01)
        if val ~= nil then
            balances[#balances + 1] = {
                label = "Balance",
                value = currency.format(val, "EUR"),
            }
        end
        return {
            title = "Intercard",
            subtitle = "Germany",
            card_number = card.uid and #card.uid > 0 and card.uid or nil,
            balances = balances,
            warnings = warnings,
        }
    end,
}

local tpf = {
    id = "tpf_desfire",
    can_parse = function(card)
        return desfire.has_app(card, "5211F2")
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)
        return {
            title = "TPF Card",
            subtitle = "Fribourg, Switzerland",
            card_number = card.uid and #card.uid > 0 and card.uid or nil,
            fields = { { label = "Note", value = "Only card identification is readable without keys." } },
            warnings = warnings,
        }
    end,
}

return { hsl, istanbulkart, leap, tampere, intercard, tpf }
