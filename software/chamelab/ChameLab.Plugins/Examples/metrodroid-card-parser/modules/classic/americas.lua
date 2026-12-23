-- Americas MIFARE Classic cards:
-- 1. CharlieCard (Boston, USA)
-- 2. Bilhete Unico (Sao Paulo, Brazil)
-- 3. bip! (Santiago, Chile)
-- 4. Metro Q (Houston, USA)
local bitutil = require("core.bitutil")
local cardlib = require("core.card")
local currency = require("core.currency")
local hash = require("core.hash")
local time = require("core.time")

-- 1. CharlieCard (Boston, USA)
local CHARLIE_HASHES = {
    "63ee95c7340fceb524cae7aab66fb1f9",
    "2114a2414d6b378e36a4e9540d1adc9f",
}

local function charlie_price(bytes, off0)
    local val = bitutil.u16_be(bytes, off0)
    if bit32.band(val, 0x8000) ~= 0 then
        val = -bit32.band(val, 0x7FFF)
    end
    return math.floor(val / 2)
end

local charlie = {
    id = "charlie",
    can_parse = function(card)
        local trailer = cardlib.get_trailer(card, 0)
        return trailer ~= nil and hash.check_sector_key_hash(trailer, "charlie", CHARLIE_HASHES) ~= nil
    end,
    parse = function(card)
        local b0 = cardlib.get_block(card, 0, 0)
        local serial = b0 and ("5-" .. string.format("%.0f", bitutil.u32_be(b0, 0))) or nil

        local s2b0 = cardlib.get_block(card, 2, 0)
        local s3b0 = cardlib.get_block(card, 3, 0)
        local bal_sec = 2
        if s2b0 and s3b0 then
            if bitutil.get_bits_be(s3b0, 81, 16) > bitutil.get_bits_be(s2b0, 81, 16) then
                bal_sec = 3
            end
        elseif s3b0 and not s2b0 then
            bal_sec = 3
        end

        local bal_b0 = cardlib.get_block(card, bal_sec, 0)
        local bal_b1 = cardlib.get_block(card, bal_sec, 1)
        local bal = bal_b1 and charlie_price(bal_b1, 5) or 0
        local start_mins = bal_b0 and bitutil.u24_be(bal_b0, 6) or 0
        local start_str = start_mins > 0 and time.mins_to_datetime(time.EPOCH_2003, start_mins) or nil

        local trips = {}
        for i = 0, 11 do
            local sec = 6 + math.floor(i / 6)
            local blk = math.floor(i / 2) % 3
            local b = cardlib.get_block(card, sec, blk)
            if b then
                local off = 7 * (i % 2)
                if bitutil.u32_be(b, off) ~= 0 then
                    local ts_mins = bitutil.u24_be(b, off)
                    local validator = bitutil.u16_be(b, off + 3)
                    local fare = charlie_price(b, off + 5)
                    local m_code = bit32.band(validator, 7)
                    local mode = "other"
                    if m_code == 0 then mode = "topup"
                    elseif m_code == 1 then mode = "bus" end
                    trips[#trips + 1] = {
                        timestamp = time.mins_to_datetime(time.EPOCH_2003, ts_mins),
                        sort_key = ts_mins,
                        mode = mode,
                        from = "Validator #" .. tostring(bit32.rshift(validator, 3)),
                        fare = currency.format(fare, "USD"),
                    }
                end
            end
        end
        table.sort(trips, function(a, b) return (a.sort_key or 0) > (b.sort_key or 0) end)
        for i = 1, #trips do trips[i].sort_key = nil end

        local fields = {}
        if start_str then
            fields[#fields + 1] = { label = "Issue Date", value = start_str }
        end
        local s8b0 = cardlib.get_block(card, 8, 0)
        if s8b0 then
            local second = bitutil.u32_be(s8b0, 0)
            if second ~= 0 and second ~= 0xFFFFFFFF then
                fields[#fields + 1] = { label = "Secondary Card Number", value = "A" .. bitutil.zero_pad(second, 10), copyable = true }
            end
        end

        return {
            title = "CharlieCard",
            subtitle = "Boston, USA (MBTA)",
            card_number = serial,
            balances = {
                { label = "Balance", value = currency.format(bal, "USD") },
            },
            fields = fields,
            trips = trips,
        }
    end,
}

-- 2. Bilhete Unico (Sao Paulo, Brazil)
local function check_value_block(b, addr)
    if not b or #b < 16 then return false end
    local v0 = bitutil.u32_be(b, 0)
    local v1 = bitutil.u32_be(b, 4)
    local v2 = bitutil.u32_be(b, 8)
    if v0 ~= bit32.bnot(v1) or v0 ~= v2 then
        return false
    end
    local inv_addr = bit32.band(bit32.bnot(addr), 0xFF)
    return b[13] == addr and b[15] == addr and b[14] == inv_addr and b[16] == inv_addr
end

local function check_crc16_sector(card, sec)
    local data = cardlib.get_sector_data(card, sec)
    if not data then return false end
    return hash.crc16_ibm(data, 0) == 0
end

local bilhete_unico = {
    id = "bilhete_unico",
    can_parse = function(card)
        if cardlib.sector_count(card) < 9 then return false end
        if not check_crc16_sector(card, 3) and not check_crc16_sector(card, 4) then
            return false
        end
        for sec = 5, 8 do
            local addr = sec * 4 + 1
            if not check_value_block(cardlib.get_block(card, sec, 1), addr) then
                return false
            end
            if not check_value_block(cardlib.get_block(card, sec, 2), addr) then
                return false
            end
        end
        return true
    end,
    parse = function(card)
        local id_b0 = cardlib.get_block(card, 2, 0)
        local serial_str = nil
        if id_b0 then
            local s_hi = bitutil.get_bits_be(id_b0, 24, 4)
            local s_lo = bitutil.get_bits_be(id_b0, 28, 32)
            serial_str = bitutil.zero_pad(s_hi, 2) .. "0 " .. bitutil.zero_pad(s_lo, 9)
        end

        local cr_b0 = cardlib.get_block(card, 8, 0)
        local cr_b1 = cardlib.get_block(card, 8, 1)
        local credit = cr_b1 and bitutil.i32_le(cr_b1, 0) or 0
        local refill_day = cr_b0 and bitutil.get_bits_be(cr_b0, 2, 14) or 0
        local refill_amt = cr_b0 and bitutil.get_bits_be(cr_b0, 29, 11) or 0
        local refill_cnt = cr_b0 and bitutil.get_bits_be(cr_b0, 44, 14) or 0

        local trip_sec = check_crc16_sector(card, 3) and 3 or 4
        local tb0 = cardlib.get_block(card, trip_sec, 0)
        local tb1 = cardlib.get_block(card, trip_sec, 1)
        local tb2 = cardlib.get_block(card, trip_sec, 2)
        local txn_cnt = tb0 and bitutil.get_bits_be(tb0, 48, 14) or 0

        local trips = {}
        if tb1 then
            local day = bitutil.get_bits_be(tb1, 76, 14)
            local mins = bitutil.get_bits_be(tb1, 90, 11)
            local fare = tb1 and bitutil.get_bits_be(tb1, 52, 16) or 0
            if day > 0 and mins < 1440 then
                trips[#trips + 1] = {
                    timestamp = time.day_minute_to_datetime(time.EPOCH_2000, day, mins),
                    mode = "bus",
                    fare = fare > 0 and currency.format(fare, "BRL") or nil,
                }
            end
        end
        if tb2 then
            local fday = bitutil.get_bits_be(tb2, 2, 14)
            local fmin = bitutil.get_bits_be(tb2, 16, 11)
            local fline = bitutil.get_bits_be(tb2, 27, 9)
            if fday > 0 and fmin < 1440 then
                trips[#trips + 1] = {
                    timestamp = time.day_minute_to_datetime(time.EPOCH_2000, fday, fmin),
                    mode = "bus",
                    line = fline > 0 and tostring(fline) or nil,
                    note = "First tap",
                }
            end
        end
        if refill_day > 0 then
            trips[#trips + 1] = {
                timestamp = time.days_to_date(time.EPOCH_2000, refill_day),
                mode = "topup",
                fare = currency.format(-refill_amt * 100, "BRL"),
                note = "Refill",
            }
        end

        return {
            title = "Bilhete Unico",
            subtitle = "Sao Paulo, Brazil",
            card_number = serial_str,
            balances = {
                { label = "Credit", value = currency.format(credit, "BRL") },
            },
            fields = {
                { label = "Trip Counter", value = tostring(txn_cnt) },
                { label = "Refill Counter", value = tostring(refill_cnt) },
            },
            trips = trips,
        }
    end,
}

-- 3. bip! (Santiago, Chile)
local CHILEBIP_HASHES = {
    "201d3ae5a9e52edd4e8efbfb1e75b42c",
    "23f0d2cfb56e189553c46af1e2ff3faf",
}

local function bip_parse_ts(raw)
    local y = bitutil.get_bits_le(raw, 15, 5) + 2000
    local m = bitutil.get_bits_le(raw, 11, 4)
    local d = bitutil.get_bits_le(raw, 6, 5)
    local hh = bitutil.get_bits_le(raw, 20, 5)
    local mm = bitutil.get_bits_le(raw, 25, 6)
    local ss = bitutil.get_bits_le(raw, 31, 6)
    if m < 1 or m > 12 or d < 1 or d > 31 then
        return nil, 0
    end
    local sk = time.days_from_civil(y, m, d) * 86400 + hh * 3600 + mm * 60 + ss
    return time.format_datetime(y, m, d, hh, mm, ss), sk
end

local chile_bip = {
    id = "chile_bip",
    can_parse = function(card)
        local trailer = cardlib.get_trailer(card, 0)
        return trailer ~= nil and hash.check_sector_key_hash(trailer, "chilebip", CHILEBIP_HASHES) ~= nil
    end,
    parse = function(card)
        local s0b1 = cardlib.get_block(card, 0, 1)
        local serial = s0b1 and string.format("%.0f", bitutil.u32_le(s0b1, 4)) or nil

        local bal_b = cardlib.get_block(card, 8, 1)
        local bal = 0
        if bal_b then
            bal = bitutil.u24_le(bal_b, 0)
            if bit32.band(bal_b[4], 0x7F) ~= 0 then
                bal = -bal
            end
        end

        local fields = {}
        local s3b1 = cardlib.get_block(card, 3, 1)
        local holder_id = s3b1 and bitutil.u32_le(s3b1, 3) or 0
        fields[#fields + 1] = {
            label = "Card Type",
            value = (holder_id == 0) and "Anonymous" or "Personal",
        }
        if holder_id ~= 0 then
            fields[#fields + 1] = { label = "Holder ID", value = tostring(holder_id) }
        end
        local s3b0 = cardlib.get_block(card, 3, 0)
        if s3b0 and s3b0[15] ~= 0 then
            local name = bitutil.read_ascii(bitutil.reverse(bitutil.slice(s3b0, 1, 14)))
            if #name > 0 then
                fields[#fields + 1] = { label = "Card Holder", value = name }
            end
        end

        local trips = {}
        for blk = 0, 2 do
            local raw = cardlib.get_block(card, 11, blk)
            if raw and not bitutil.is_all_zero(raw, 1, 14) then
                local ts, sk = bip_parse_ts(raw)
                local ttype = raw[9]
                local fare = bitutil.get_bits_le(raw, 82, 16)
                local mode = "other"
                if ttype == 0x45 then mode = "metro"
                elseif ttype == 0x46 then mode = "bus" end
                if ts then
                    trips[#trips + 1] = {
                        timestamp = ts,
                        sort_key = sk,
                        mode = mode,
                        fare = currency.format(fare, "CLP"),
                    }
                end
            end
        end
        for blk = 0, 2 do
            local raw = cardlib.get_block(card, 10, blk)
            if raw and not bitutil.is_all_zero(raw, 1, 14) then
                local ts, sk = bip_parse_ts(raw)
                local amt = bitutil.get_bits_le(raw, 74, 16)
                if ts then
                    trips[#trips + 1] = {
                        timestamp = ts,
                        sort_key = sk,
                        mode = "topup",
                        fare = currency.format(-amt, "CLP"),
                        note = "Top-up",
                    }
                end
            end
        end
        table.sort(trips, function(a, b) return (a.sort_key or 0) > (b.sort_key or 0) end)
        for i = 1, #trips do trips[i].sort_key = nil end

        return {
            title = "bip!",
            subtitle = "Santiago, Chile",
            card_number = serial,
            balances = {
                { label = "Balance", value = currency.format(bal, "CLP") },
            },
            fields = fields,
            trips = trips,
        }
    end,
}

-- 4. Metro Q (Houston, USA)
local function metroq_date(bytes, bit_off)
    local y = bitutil.get_bits_be(bytes, bit_off, 8) + 2000
    local m = bitutil.get_bits_be(bytes, bit_off + 8, 4)
    local d = bitutil.get_bits_be(bytes, bit_off + 12, 5)
    return time.format_date(y, m, d)
end

local metro_q = {
    id = "metro_q",
    can_parse = function(card)
        local b1 = cardlib.get_block(card, 0, 1)
        local b2 = cardlib.get_block(card, 0, 2)
        if not b1 or not b2 then return false end
        for j = 1, 7 do
            if bitutil.u16_be(b1, j * 2) ~= 0x5420 then return false end
        end
        for j = 0, 7 do
            if j ~= 6 and bitutil.u16_be(b2, j * 2) ~= 0x5420 then return false end
        end
        return true
    end,
    parse = function(card)
        local s1b2 = cardlib.get_block(card, 1, 2)
        local serial = s1b2 and bitutil.zero_pad(bitutil.u32_be(s1b2, 0), 8) or nil
        local s8b0 = cardlib.get_block(card, 8, 0)
        local s8b1 = cardlib.get_block(card, 8, 1)
        local bblk = s8b0
        if s8b0 and s8b1 and bitutil.get_bits_be(s8b1, 93, 8) >= bitutil.get_bits_be(s8b0, 93, 8) then
            bblk = s8b1
        elseif s8b1 and not s8b0 then
            bblk = s8b1
        end
        local bal = bblk and bitutil.get_bits_be(bblk, 77, 16) or 0
        local prod = bblk and bitutil.get_bits_be(bblk, 8, 12) or 0
        local prod_name = (prod == 501 and "Fare Card") or (prod == 401 and "Day Pass") or tostring(prod)
        local s1b0 = cardlib.get_block(card, 1, 0)
        local exp = s1b0 and metroq_date(s1b0, 0) or nil
        local d1 = s1b0 and metroq_date(s1b0, 24) or nil
        local fields = {
            { label = "Product", value = prod_name },
        }
        if exp then fields[#fields + 1] = { label = "Expiry Date", value = exp } end
        if d1 then fields[#fields + 1] = { label = "Issue / Date 1", value = d1 } end

        return {
            title = "Metro Q",
            subtitle = "Houston, USA (METRO)",
            card_number = serial,
            balances = {
                { label = prod_name, value = currency.format(bal, "USD"), note = exp and ("Expires " .. exp) or nil },
            },
            fields = fields,
        }
    end,
}

return { charlie, bilhete_unico, chile_bip, metro_q }
