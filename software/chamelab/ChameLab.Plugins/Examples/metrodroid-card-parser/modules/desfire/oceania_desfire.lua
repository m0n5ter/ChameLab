-- Oceania MIFARE DESFire cards: Opal, Myki, Adelaide Metrocard, AT HOP
-- Ported from Metrodroid (revision b910c180, GPL-3.0-or-later).
local bitutil = require("core.bitutil")
local currency = require("core.currency")
local desfire = require("core.desfire")
local time = require("core.time")

local OPAL_MODES = {
    [0] = "Rail / Metro",
    [1] = "Ferry",
    [2] = "Bus",
}

local OPAL_ACTIONS = {
    [0] = "None",
    [1] = "New",
    [2] = "Tap On (New)",
    [3] = "Tap On (Transfer)",
    [4] = "Tap On (Same Vehicle)",
    [5] = "Tap Off (New)",
    [6] = "Tap Off (Transfer)",
    [7] = "Tap Off (Reversal)",
    [8] = "Tap Off (Rejected)",
    [9] = "Tap On (Rejected)",
}

local opal = {
    id = "opal_desfire",
    can_parse = function(card)
        return desfire.has_app(card, "314553")
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)

        local f7 = desfire.get_file_bytes(card, "314553", 0x07)
        local serial = nil
        local balances = {}
        local fields = {}

        if f7 and #f7 >= 16 then
            local check = bitutil.get_bits_le(f7, 0, 4)
            local serial_num = bitutil.get_bits_le(f7, 4, 32)
            serial = string.format("308522%09d%d", serial_num, check)

            local bal = bitutil.get_bits_signed_le(f7, 58, 21)
            balances[#balances + 1] = {
                label = "Balance",
                value = currency.format(bal, "AUD"),
            }

            local days = bitutil.get_bits_le(f7, 79, 15)
            local mins = bitutil.get_bits_le(f7, 94, 11)
            if days > 0 then
                local ts = time.day_minute_to_datetime(time.EPOCH_1980, days, mins)
                if ts then fields[#fields + 1] = { label = "Last Transaction", value = ts } end
            end

            local mode = bitutil.get_bits_le(f7, 105, 3)
            local action = bitutil.get_bits_le(f7, 108, 4)
            local usage = bitutil.get_bits_le(f7, 112, 4)
            local auto_topup = bitutil.get_bits_le(f7, 116, 1)
            local weekly = bitutil.get_bits_le(f7, 117, 4)

            fields[#fields + 1] = { label = "Last Mode", value = OPAL_MODES[mode] or tostring(mode) }
            fields[#fields + 1] = { label = "Last Action", value = OPAL_ACTIONS[action] or tostring(action) }
            fields[#fields + 1] = { label = "Weekly Trips", value = tostring(weekly) }
            fields[#fields + 1] = { label = "Usage Count", value = tostring(usage) }
            fields[#fields + 1] = { label = "Auto Top-up", value = auto_topup == 1 and "Yes" or "No" }
        else
            warnings[#warnings + 1] = "Opal data file (0x07) unavailable: " .. desfire.file_status(card, "314553", 0x07)
        end

        return {
            title = "Opal",
            subtitle = "Sydney, NSW, Australia",
            card_number = serial,
            balances = balances,
            fields = fields,
            warnings = warnings,
        }
    end,
}

local myki = {
    id = "myki_desfire",
    can_parse = function(card)
        return desfire.has_app(card, "0011F2")
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)

        local serial = nil
        local f = desfire.get_file_bytes(card, "0011F2", 0x0F)
        if f and #f >= 8 then
            local s1 = bitutil.u32_le(f, 0)
            local s2 = bitutil.u32_le(f, 4)
            if s1 == 308425 and s2 <= 99999999 then
                local body = string.format("%06d%08d", s1, s2)
                serial = body .. tostring(desfire.luhn_check_digit(body))
            end
        end

        return {
            title = "Myki",
            subtitle = "Melbourne, VIC, Australia",
            card_number = serial,
            fields = { { label = "Note", value = "Myki balance and trips are encrypted; only card number is readable." } },
            warnings = warnings,
        }
    end,
}

local adelaide = {
    id = "adelaide_metrocard_desfire",
    can_parse = function(card)
        return desfire.has_app(card, "00B001")
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)
        local serial = card.uid and #card.uid > 0 and card.uid or nil
        return {
            title = "Adelaide Metrocard",
            subtitle = "Adelaide, SA, Australia",
            card_number = serial,
            warnings = warnings,
        }
    end,
}

local athop = {
    id = "athop_desfire",
    can_parse = function(card)
        return desfire.has_app(card, "405501")
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)
        local serial = card.uid and #card.uid > 0 and card.uid or nil
        return {
            title = "AT HOP",
            subtitle = "Auckland, New Zealand",
            card_number = serial,
            fields = { { label = "Note", value = "Only card identification is readable without operator keys." } },
            warnings = warnings,
        }
    end,
}

return { opal, myki, adelaide, athop }
