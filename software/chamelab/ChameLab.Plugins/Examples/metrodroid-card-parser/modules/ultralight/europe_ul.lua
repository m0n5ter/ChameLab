-- European (non-Russia) MIFARE Ultralight cards:
-- 1. OV-chipkaart single-use (Netherlands)
-- 2. HSL / Tampere Ultralight (Finland)
-- 3. Venezia Ultralight (Venice, Italy)
local bitutil = require("core.bitutil")
local cardlib = require("core.card")
local en1545 = require("core.en1545")
local time = require("core.time")

-- 1. OV-chipkaart single-use (Netherlands)
local ovc_ul = {
    id = "ovc_ul",
    can_parse = function(card)
        local p4 = cardlib.get_page(card, 4)
        local p5 = cardlib.get_page(card, 5)
        if not p4 or not p5 then return false end
        if p4[1] ~= 0xC0 and p4[1] ~= 0xC8 then return false end
        -- Guard against random bytes: require plausible EN1545 day in page 4..7
        local raw = cardlib.read_pages(card, 4, 4)
        if not raw then return false end
        local days = bitutil.get_bits_be(raw, 28, 14)
        return days >= 3000 and days <= 16000
    end,
    parse = function(card)
        local trips = {}
        for _, off in ipairs({ 4, 8 }) do
            local raw = cardlib.read_pages(card, off, 4)
            if raw and not bitutil.is_all_zero(raw) then
                local days = bitutil.get_bits_be(raw, 28, 14)
                local mins = bitutil.get_bits_be(raw, 42, 11)
                if days > 0 and mins < 1440 then
                    local company = bitutil.get_bits_be(raw, 56, 16)
                    local station = bitutil.get_bits_be(raw, 88, 16)
                    trips[#trips + 1] = {
                        timestamp = en1545.parse_datetime(days, mins),
                        sort_key = days * 1440 + mins,
                        mode = "metro",
                        agency = "Agency #" .. tostring(company),
                        from = station > 0 and ("Station #" .. tostring(station)) or nil,
                    }
                end
            end
        end
        table.sort(trips, function(a, b) return (a.sort_key or 0) > (b.sort_key or 0) end)
        for i = 1, #trips do trips[i].sort_key = nil end

        return {
            title = "OV-chipkaart (single-use)",
            subtitle = "Netherlands",
            trips = trips,
        }
    end,
}

-- 2. HSL / Tampere Ultralight (Finland)
local hsl_ul = {
    id = "hsl_ul",
    can_parse = function(card)
        local p4 = cardlib.get_page(card, 4)
        if not p4 then return false end
        local ver = bitutil.get_bits_be(p4, 0, 4)
        local app_id = bitutil.get_bits_be(p4, 8, 24)
        return (ver == 1 or ver == 2) and app_id == 0x924621
    end,
    parse = function(card)
        local p4 = cardlib.get_page(card, 4)
        local p5 = cardlib.get_page(card, 5)
        local p45 = cardlib.read_pages(card, 4, 2)
        local ver = bitutil.get_bits_be(p4, 0, 4)
        local city = p5 and p5[1] or 0
        local is_tampere = (city == 0x13)

        local serial = nil
        local uid = cardlib.uid_bytes(card)
        if uid and #uid >= 7 and p45 and p5 then
            local a = bitutil.u24_be(uid, 1)
            local b = bitutil.u24_be(uid, 4)
            local num = bit32.band(bit32.bxor(a, b), 0x7FFFFF)
            local prefix = bitutil.to_hex(bitutil.slice(p45, 1, 5))
            local suffix = string.format("%X", bitutil.get_bits_be(p5, 16, 4))
            serial = prefix .. bitutil.zero_pad(num, 7) .. suffix
        end

        return {
            title = is_tampere and "Tampere Ultralight" or "HSL Ultralight",
            subtitle = is_tampere and "Tampere, Finland" or "Helsinki, Finland",
            card_number = serial,
            fields = {
                { label = "Application Version", value = tostring(ver) },
                { label = "City Code", value = string.format("0x%02X", city) },
            },
        }
    end,
}

-- 3. Venezia Ultralight (Venice, Italy)
local VENEZIA_MAGIC = {
    [ 0x30DE ] = true,
    [ 0x3186 ] = true,
    [ 0x4CA8 ] = true,
    [ 0x6221 ] = true,
}

local venezia_ul = {
    id = "venezia_ul",
    can_parse = function(card)
        local p3 = cardlib.get_page(card, 3)
        if not p3 then return false end
        return VENEZIA_MAGIC[bitutil.u16_be(p3, 0)] == true
    end,
    parse = function(card)
        local p0 = cardlib.get_page(card, 0)
        local p1 = cardlib.get_page(card, 1)
        local p3 = cardlib.get_page(card, 3)
        local head = cardlib.read_pages(card, 4, 4)
        local serial = nil
        if p0 and p1 then
            local s_bytes = bitutil.concat(bitutil.slice(p0, 0, 3), p1)
            serial = string.format("%.0f", bitutil.uint_le(s_bytes, 0, #s_bytes))
        end

        local otp = p3 and bitutil.u16_be(p3, 2) or 0
        local tariff = head and bitutil.get_bits_be(head, 36, 16) or 0

        local trips = {}
        for _, off in ipairs({ 8, 12 }) do
            local raw = cardlib.read_pages(card, off, 4)
            if raw and not bitutil.is_all_zero(raw, 1, 11) then
                local trip_fmt = head and bitutil.get_bits_be(head, 32, 4) or 2
                local t_off = (trip_fmt == 1) and 11 or 8
                local t_val = bitutil.get_bits_be(raw, t_off, 11)
                local d_val = bitutil.get_bits_be(raw, t_off + 27, 16)
                local hh, mm = en1545.parse_time_packed11(t_val)
                local d_str = en1545.parse_date_packed(d_val, 2000)
                if d_str then
                    trips[#trips + 1] = {
                        timestamp = string.format("%s %02d:%02d", d_str, hh, mm),
                        mode = "ferry",
                        agency = "ACTV Venezia",
                    }
                end
            end
        end

        return {
            title = "Venezia Ultralight",
            subtitle = "Venice, Italy (ACTV)",
            card_number = serial,
            subscriptions = {
                {
                    name = string.format("ACTV Ticket (0x%04X)", tariff),
                    status = (otp == 0) and "Unused" or "Started",
                },
            },
            trips = trips,
        }
    end,
}

return { ovc_ul, hsl_ul, venezia_ul }
