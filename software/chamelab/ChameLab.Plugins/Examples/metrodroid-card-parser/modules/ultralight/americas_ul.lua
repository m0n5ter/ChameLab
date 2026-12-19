-- Americas MIFARE Ultralight cards:
-- 1. Clipper Ultralight (San Francisco Bay Area, USA)
local bitutil = require("core.bitutil")
local cardlib = require("core.card")
local time = require("core.time")

local TICKET_TYPES = {
    [ 0x04 ] = "Adult",
    [ 0x44 ] = "Senior",
    [ 0x84 ] = "RTC (Disabled)",
    [ 0xC4 ] = "Youth",
}

local clipper_ul = {
    id = "clipper_ul",
    can_parse = function(card)
        local p3 = cardlib.get_page(card, 3)
        local p4 = cardlib.get_page(card, 4)
        local p5 = cardlib.get_page(card, 5)
        if not p3 or not p4 or not p5 then return false end
        -- Strict check: page 4 byte 0 == 0x13 and known ticket type byte or non-zero base date
        if p4[1] ~= 0x13 then return false end
        return TICKET_TYPES[p4[2]] ~= nil or bitutil.u16_be(p5, 2) > 0
    end,
    parse = function(card)
        local p3 = cardlib.get_page(card, 3)
        local p4 = cardlib.get_page(card, 4)
        local p5 = cardlib.get_page(card, 5)
        local serial = p3 and string.format("%.0f", bitutil.u32_be(p3, 0)) or nil
        local ttype = p4[2]
        local product = bitutil.u16_be(p5, 0)
        local base_date = bitutil.u16_be(p5, 2)

        local trips = {}
        local latest_seq = -1
        local trips_rem = nil
        for _, off in ipairs({ 6, 11 }) do
            local raw = cardlib.read_pages(card, off, 5)
            if raw and not bitutil.is_all_zero(raw) then
                local seq = bitutil.get_bits_be(raw, 48, 5)
                local mins = bitutil.u16_be(raw, 1)
                local rem = raw[8]
                if seq > latest_seq then
                    latest_seq = seq
                    trips_rem = rem
                end
                if base_date > 0 then
                    -- Clipper epoch is 1900-01-01; 1970-01-01 is day 25567
                    local ts = time.day_minute_to_datetime(0, base_date - 25567, mins)
                    trips[#trips + 1] = {
                        timestamp = ts,
                        mode = "bus",
                        agency = "SFMTA / Muni",
                    }
                end
            end
        end

        local subs = {
            {
                name = string.format("Clipper Ticket (0x%04X)", product),
                remaining = trips_rem and (tostring(trips_rem) .. " trips") or nil,
            },
        }

        local fields = {
            { label = "Ticket Type", value = TICKET_TYPES[ttype] or string.format("0x%02X", ttype) },
        }
        if base_date > 0 then
            local bd = time.days_to_date(0, base_date - 25567)
            if bd then fields[#fields + 1] = { label = "Base Date", value = bd } end
        end

        return {
            title = "Clipper Ultralight",
            subtitle = "San Francisco Bay Area, USA",
            card_number = serial,
            fields = fields,
            subscriptions = subs,
            trips = trips,
        }
    end,
}

return { clipper_ul }
