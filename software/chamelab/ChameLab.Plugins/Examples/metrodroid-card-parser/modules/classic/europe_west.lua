-- Western Europe (non-Russia) MIFARE Classic cards:
-- 1. RicaricaMi (Milan, Italy)
-- 2. Selecta France (France)
-- 3. Bonobus (Cadiz, Spain)
local bitutil = require("core.bitutil")
local cardlib = require("core.card")
local currency = require("core.currency")
local en1545 = require("core.en1545")
local hash = require("core.hash")
local time = require("core.time")

-- 1. RicaricaMi (Milan, Italy)
local ricaricami = {
    id = "ricaricami",
    can_parse = function(card)
        local b1 = cardlib.get_block(card, 0, 1)
        local b2 = cardlib.get_block(card, 0, 2)
        if not b1 or not b2 then return false end
        -- MAD sector 0 blocks 1-2 contain AID 0x0221 for RicaricaMi sectors
        local matches = 0
        for j = 1, 7 do
            if bitutil.u16_be(b1, j * 2) == 0x0221 then matches = matches + 1 end
        end
        for j = 0, 7 do
            if bitutil.u16_be(b2, j * 2) == 0x0221 then matches = matches + 1 end
        end
        return matches >= 6
    end,
    parse = function(card)
        local s1b0 = cardlib.get_block(card, 1, 0)
        local s1b1 = cardlib.get_block(card, 1, 1)
        local fields = {}
        if s1b0 then
            local birth = en1545.parse_date_bcd(s1b0, 9)
            local valid_end = en1545.parse_date(bitutil.get_bits_be(s1b0, 88, 14))
            if birth then fields[#fields + 1] = { label = "Holder Birth Date", value = birth } end
            if valid_end then fields[#fields + 1] = { label = "Expiry Date", value = valid_end } end
        end
        if s1b1 then
            local issue = en1545.parse_date(bitutil.get_bits_be(s1b1, 64, 14))
            if issue then fields[#fields + 1] = { label = "Issue Date", value = issue } end
        end

        local trips = {}
        for i = 0, 5 do
            local base = 10 * 3 + 2 + i * 2
            local d1 = cardlib.get_block(card, math.floor(base / 3), base % 3)
            local d2 = cardlib.get_block(card, math.floor((base + 1) / 3), (base + 1) % 3)
            if d1 and d2 then
                local raw = bitutil.concat(d1, d2)
                if not bitutil.is_all_zero(raw) then
                    local days = bitutil.get_bits_be(raw, 0, 14)
                    local mins = bitutil.get_bits_be(raw, 14, 11)
                    if days > 0 and mins < 1440 then
                        trips[#trips + 1] = {
                            timestamp = en1545.parse_datetime(days, mins),
                            sort_key = days * 1440 + mins,
                            mode = "metro",
                            agency = "ATM Milano",
                        }
                    end
                end
            end
        end
        table.sort(trips, function(a, b) return (a.sort_key or 0) > (b.sort_key or 0) end)
        for i = 1, #trips do trips[i].sort_key = nil end

        return {
            title = "RicaricaMi",
            subtitle = "Milan, Italy (ATM)",
            fields = fields,
            trips = trips,
        }
    end,
}

-- 2. Selecta France
local selecta = {
    id = "selecta_france",
    can_parse = function(card)
        local b1 = cardlib.get_block(card, 0, 1)
        if not b1 then return false end
        return bitutil.u16_be(b1, 2) == 0x0938
    end,
    parse = function(card)
        local s1b0 = cardlib.get_block(card, 1, 0)
        local s1b2 = cardlib.get_block(card, 1, 2)
        local serial = s1b0 and tostring(bitutil.u24_be(s1b0, 13)) or nil
        local bal = s1b2 and bitutil.u24_be(s1b2, 0) or 0
        return {
            title = "Selecta France",
            subtitle = "France (Vending Payment Card)",
            card_number = serial,
            balances = {
                { label = "Balance", value = currency.format(bal, "EUR") },
            },
        }
    end,
}

-- 3. Bonobus (Cadiz, Spain)
local BONOBUS_HASHES = {
    "cc2f0d405a4968f95100f776161929f6",
}

local function bonobus_date(v)
    if v == 0 then return nil end
    local y = bit32.rshift(v, 9) + 2000
    local m = bit32.band(bit32.rshift(v, 5), 0x0F)
    local d = bit32.band(v, 0x1F)
    return time.format_date(y, m, d)
end

local bonobus = {
    id = "bonobus",
    can_parse = function(card)
        local trailer = cardlib.get_trailer(card, 0)
        return trailer ~= nil and hash.check_sector_key_hash(trailer, "cadiz", BONOBUS_HASHES) ~= nil
    end,
    parse = function(card)
        local b0 = cardlib.get_block(card, 0, 0)
        local b2 = cardlib.get_block(card, 0, 2)
        local s4b0 = cardlib.get_block(card, 4, 0)
        local serial = b0 and string.format("%.0f", bitutil.u32_le(b0, 0)) or nil
        local bal = s4b0 and bitutil.i32_le(s4b0, 0) or 0
        local issue = b2 and bonobus_date(bitutil.u16_be(b2, 10)) or nil
        local expiry = b2 and bonobus_date(bitutil.u16_be(b2, 12)) or nil

        local fields = {}
        if issue then fields[#fields + 1] = { label = "Issue Date", value = issue } end
        if expiry then fields[#fields + 1] = { label = "Expiry Date", value = expiry } end

        return {
            title = "Bonobus",
            subtitle = "Cadiz, Spain",
            card_number = serial,
            balances = {
                { label = "Balance", value = currency.format(bal, "EUR") },
            },
            fields = fields,
        }
    end,
}

return { ricaricami, selecta, bonobus }
