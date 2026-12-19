-- Eastern Europe & Caucasus (non-Russia) MIFARE Classic cards:
-- 1. Kyiv Metro (Ukraine)
-- 2. Kyiv Digital (Ukraine)
-- 3. Warszawska Karta Miejska (Warsaw, Poland)
-- 4. Tartu Bus (Tartu, Estonia)
-- 5. Metromoney (Tbilisi, Georgia)
local bitutil = require("core.bitutil")
local cardlib = require("core.card")
local currency = require("core.currency")
local hash = require("core.hash")
local time = require("core.time")

-- 1. Kyiv Metro (Ukraine)
local KIEV_HASHES = {
    "902a69a9d68afa1ddac7b61a512f7d4f",
}

local function kiev_trip_ts(b)
    local y = bitutil.get_bits_be(b, 17, 5) + 2000
    local m = bitutil.get_bits_be(b, 13, 4)
    local d = bitutil.get_bits_be(b, 8, 5)
    local hh = bitutil.get_bits_be(b, 33, 5)
    local mm = bitutil.get_bits_be(b, 27, 6)
    local ss = bitutil.get_bits_be(b, 22, 5)
    if m < 1 or m > 12 or d < 1 or d > 31 then return nil, 0 end
    local sk = time.days_from_civil(y, m, d) * 86400 + hh * 3600 + mm * 60 + ss
    return time.format_datetime(y, m, d, hh, mm, ss), sk
end

local kiev_metro = {
    id = "kiev_metro",
    can_parse = function(card)
        local trailer = cardlib.get_trailer(card, 1)
        return trailer ~= nil and hash.check_sector_key_hash(trailer, "kiev", KIEV_HASHES) ~= nil
    end,
    parse = function(card)
        local s1b0 = cardlib.get_block(card, 1, 0)
        local serial = nil
        if s1b0 then
            local rev = bitutil.reverse(bitutil.slice(s1b0, 6, 8))
            serial = bitutil.group_string(bitutil.to_hex_lower(rev), " ", 4, 4, 4, 4)
        end

        local trips = {}
        for i = 0, 5 do
            local b = cardlib.get_block(card, 3 + math.floor(i / 3), i % 3)
            if b and bitutil.u32_be(b, 0) ~= 0 then
                local ts, sk = kiev_trip_ts(b)
                if ts then
                    local ttype = string.format("%02x/%02x/%02x/%x", b[1], b[7], b[9], bitutil.get_bits_be(b, 88, 10))
                    local validator = bitutil.get_bits_be(b, 56, 8)
                    trips[#trips + 1] = {
                        timestamp = ts,
                        sort_key = sk,
                        mode = (ttype == "84/04/40/53") and "metro" or "other",
                        agency = (ttype == "84/04/40/53") and "Kyiv Metro" or nil,
                        from = "Validator #" .. tostring(validator),
                    }
                end
            end
        end
        table.sort(trips, function(a, b) return (a.sort_key or 0) > (b.sort_key or 0) end)
        for i = 1, #trips do trips[i].sort_key = nil end

        return {
            title = "Kyiv Metro",
            subtitle = "Kyiv, Ukraine",
            card_number = serial,
            trips = trips,
        }
    end,
}

-- 2. Kyiv Digital (Ukraine) - Pilet ekaart:5
local kiev_digital = {
    id = "kiev_digital",
    can_parse = function(card)
        local s0b1 = cardlib.get_block(card, 0, 1)
        local s2b0 = cardlib.get_block(card, 2, 0)
        local s2b1 = cardlib.get_block(card, 2, 1)
        if not s0b1 or not s2b0 or not s2b1 then return false end
        if bitutil.u32_be(s0b1, 2) ~= 0x563D563C then return false end
        return bitutil.read_ascii(s2b0, 7, 9) == "pilet.ee:" and bitutil.read_ascii(s2b1, 0, 8) == "ekaart:5"
    end,
    parse = function(card)
        local s2b1 = cardlib.get_block(card, 2, 1)
        local s2b2 = cardlib.get_block(card, 2, 2)
        local serial = nil
        if s2b1 and s2b2 then
            local raw = bitutil.read_ascii(s2b1, 8, 8) .. bitutil.read_ascii(s2b2, 0, 16)
            serial = string.match(raw, "%d+")
        end
        return {
            title = "Kyiv Digital",
            subtitle = "Kyiv, Ukraine",
            card_number = serial,
            warnings = { "Balance and trip history are stored server-side or in locked sectors." },
        }
    end,
}

-- 3. Warszawska Karta Miejska (Warsaw, Poland)
local function warsaw_date(b, off)
    if bitutil.get_bits_be(b, off, 16) == 0 then return nil end
    local y = bitutil.get_bits_be(b, off, 7) + 2000
    local m = bitutil.get_bits_be(b, off + 7, 4)
    local d = bitutil.get_bits_be(b, off + 11, 5)
    return time.format_date(y, m, d)
end

local function warsaw_datetime(b, off)
    if bitutil.get_bits_be(b, off, 26) == 0 then return nil, 0 end
    local y = bitutil.get_bits_be(b, off, 6) + 2000
    local m = bitutil.get_bits_be(b, off + 6, 4)
    local d = bitutil.get_bits_be(b, off + 10, 5)
    local hh = bitutil.get_bits_be(b, off + 15, 5)
    local mm = bitutil.get_bits_be(b, off + 20, 6)
    if m < 1 or m > 12 or d < 1 or d > 31 then return nil, 0 end
    local sk = time.days_from_civil(y, m, d) * 1440 + hh * 60 + mm
    return time.format_datetime(y, m, d, hh, mm), sk
end

local warsaw = {
    id = "warsaw",
    can_parse = function(card)
        local toc = cardlib.get_block(card, 0, 1)
        if not toc then return false end
        return bitutil.u16_be(toc, 2) == 0x1320
            and bitutil.u16_be(toc, 4) == 0x1320
            and bitutil.u16_be(toc, 6) == 0x1320
    end,
    parse = function(card)
        local b0 = cardlib.get_block(card, 0, 0)
        local serial = b0 and (bitutil.zero_pad(b0[4], 3) .. " " .. bitutil.zero_pad(bitutil.u24_le(b0, 0), 8)) or nil

        local trips = {}
        local best_sub = nil
        local best_sk = -1
        for _, sec in ipairs({ 2, 3 }) do
            local sb0 = cardlib.get_block(card, sec, 0)
            if sb0 then
                local ts, sk = warsaw_datetime(sb0, 44)
                local exp = warsaw_date(sb0, 16)
                local ttype = bitutil.get_bits_be(sb0, 32, 12)
                if ts then
                    trips[#trips + 1] = {
                        timestamp = ts,
                        sort_key = sk,
                        mode = "other",
                    }
                end
                if exp and sk >= best_sk then
                    best_sk = sk
                    best_sub = {
                        name = (ttype == 0xBF6) and "90-day Ticket" or string.format("Ticket 0x%03X", ttype),
                        valid_to = exp,
                    }
                end
            end
        end
        table.sort(trips, function(a, b) return (a.sort_key or 0) > (b.sort_key or 0) end)
        for i = 1, #trips do trips[i].sort_key = nil end

        local subs = {}
        if best_sub then subs[1] = best_sub end

        return {
            title = "Warszawska Karta Miejska",
            subtitle = "Warsaw, Poland (ZTM)",
            card_number = serial,
            subscriptions = subs,
            trips = trips,
        }
    end,
}

-- 4. Tartu Bus (Tartu, Estonia) - Pilet ekaart:2
local tartu = {
    id = "tartu",
    can_parse = function(card)
        local s0b1 = cardlib.get_block(card, 0, 1)
        local s1b0 = cardlib.get_block(card, 1, 0)
        local s1b1 = cardlib.get_block(card, 1, 1)
        if not s0b1 or not s1b0 or not s1b1 then return false end
        if bitutil.u32_be(s0b1, 2) ~= 0x03E103E1 then return false end
        return bitutil.read_ascii(s1b0, 7, 9) == "pilet.ee:" and bitutil.read_ascii(s1b1, 0, 8) == "ekaart:2"
    end,
    parse = function(card)
        local s1b1 = cardlib.get_block(card, 1, 1)
        local s1b2 = cardlib.get_block(card, 1, 2)
        local serial = nil
        if s1b1 and s1b2 then
            local raw = bitutil.read_ascii(s1b1, 8, 8) .. bitutil.read_ascii(s1b2, 0, 16)
            serial = string.match(raw, "%d+")
        end
        return {
            title = "Tartu Bus",
            subtitle = "Tartu, Estonia (Pilet.ee)",
            card_number = serial,
            warnings = { "Balance and ticket details are stored server-side." },
        }
    end,
}

-- 5. Metromoney (Tbilisi, Georgia)
local METROMONEY_HASHES = {
    "c48676dac68ec332570a7c20e12e08cb",
    "5d2457ed5f196e1757b43d074216d0d0",
}

local function metromoney_date(b, off)
    if not b then return nil end
    local y = bitutil.get_bits_be(b, off, 6) + 2000
    local m = bitutil.get_bits_be(b, off + 6, 4)
    local d = bitutil.get_bits_be(b, off + 10, 5)
    local hh = bitutil.get_bits_be(b, off + 15, 5)
    local mm = bitutil.get_bits_be(b, off + 20, 6)
    local ss = bitutil.get_bits_be(b, off + 26, 6)
    return time.format_datetime(y, m, d, hh, mm, ss)
end

local metromoney = {
    id = "metromoney",
    can_parse = function(card)
        local trailer = cardlib.get_trailer(card, 0)
        return trailer ~= nil and hash.check_sector_key_hash(trailer, "metromoney", METROMONEY_HASHES) ~= nil
    end,
    parse = function(card)
        local b0 = cardlib.get_block(card, 0, 0)
        local s1b1 = cardlib.get_block(card, 1, 1)
        local serial = b0 and bitutil.zero_pad(bitutil.u32_le(b0, 0), 10) or nil
        local bal = s1b1 and bitutil.i32_le(s1b1, 0) or 0

        local fields = {}
        local d1 = metromoney_date(cardlib.get_block(card, 0, 1), 48)
        local d2 = metromoney_date(cardlib.get_block(card, 1, 2), 32)
        if d1 then fields[#fields + 1] = { label = "Timestamp 1", value = d1 } end
        if d2 then fields[#fields + 1] = { label = "Timestamp 2", value = d2 } end

        return {
            title = "Metromoney",
            subtitle = "Tbilisi, Georgia",
            card_number = serial,
            balances = {
                { label = "Balance", value = currency.format(bal, "GEL") },
            },
            fields = fields,
        }
    end,
}

return { kiev_metro, kiev_digital, warsaw, tartu, metromoney }
