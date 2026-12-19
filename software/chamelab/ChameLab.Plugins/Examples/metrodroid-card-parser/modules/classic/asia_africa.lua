-- Asia & Africa MIFARE Classic cards:
-- 1. EasyCard (Taipei, Taiwan)
-- 2. Touch 'n Go (Malaysia)
-- 3. KomuterLink (Malaysia)
-- 4. Gautrain (Gauteng, South Africa)
local bitutil = require("core.bitutil")
local cardlib = require("core.card")
local currency = require("core.currency")
local en1545 = require("core.en1545")
local time = require("core.time")

-- 1. EasyCard (Taipei, Taiwan)
local EASYCARD_MAGIC = "0E140001070208030904081000000000"

local easycard = {
    id = "easycard",
    can_parse = function(card)
        local b1 = cardlib.get_block(card, 0, 1)
        return b1 ~= nil and bitutil.equals_hex(b1, EASYCARD_MAGIC)
    end,
    parse = function(card)
        local s2b0 = cardlib.get_block(card, 2, 0)
        local bal = s2b0 and bitutil.i32_le(s2b0, 0) or 0

        local trips = {}
        local seen_ts = {}

        -- Top-up in sector 2 block 2
        local topup = cardlib.get_block(card, 2, 2)
        if topup and not bitutil.is_all_zero(topup) then
            local ts = bitutil.u32_le(topup, 1)
            local amt = bitutil.u16_le(topup, 6)
            if ts > 0 then
                trips[#trips + 1] = {
                    timestamp = time.secs_to_datetime(time.EPOCH_1970, ts, 0),
                    sort_key = ts,
                    mode = "topup",
                    fare = currency.format(-amt, "TWD"),
                    note = "Top-up",
                }
            end
        end

        -- Trips in sector 3 blocks 1..2, sector 4 blocks 0..2, sector 5 blocks 0..2
        local slots = {
            { 3, 1 }, { 3, 2 },
            { 4, 0 }, { 4, 1 }, { 4, 2 },
            { 5, 0 }, { 5, 1 }, { 5, 2 },
        }
        for _, sb in ipairs(slots) do
            local b = cardlib.get_block(card, sb[1], sb[2])
            if b and not bitutil.is_all_zero(b) then
                local ts = bitutil.u32_le(b, 1)
                if ts > 0 and not seen_ts[ts] then
                    seen_ts[ts] = true
                    local fare = bitutil.u16_le(b, 6)
                    local loc = b[12]
                    local is_end = (b[6] == 0x11)
                    local mode = "metro"
                    if loc == 5 then mode = "bus"
                    elseif loc == 1 then mode = "other" end
                    trips[#trips + 1] = {
                        timestamp = time.secs_to_datetime(time.EPOCH_1970, ts, 0),
                        sort_key = ts,
                        mode = mode,
                        from = (loc ~= 1 and loc ~= 5 and loc > 0) and ("Station #" .. tostring(loc)) or nil,
                        fare = fare > 0 and currency.format(fare, "TWD") or nil,
                        note = is_end and "Tap off" or "Tap on",
                    }
                end
            end
        end
        table.sort(trips, function(a, b) return (a.sort_key or 0) > (b.sort_key or 0) end)
        for i = 1, #trips do trips[i].sort_key = nil end

        return {
            title = "EasyCard",
            subtitle = "Taipei, Taiwan",
            balances = {
                { label = "Balance", value = currency.format(bal, "TWD") },
            },
            trips = trips,
        }
    end,
}

-- 2. Touch 'n Go (Malaysia)
local TNG_MAGIC = "000102030405060708090A0B0C0D0E0F"

local function tng_daystamp(b, off0)
    if not b then return nil end
    local y = bitutil.get_bits_be(b, off0 * 8 + 1, 6) + 1990
    local m = bitutil.get_bits_be(b, off0 * 8 + 7, 4)
    local d = bitutil.get_bits_be(b, off0 * 8 + 11, 5)
    return time.format_date(y, m, d)
end

local function tng_timestamp(b, off0)
    local hh = bitutil.get_bits_be(b, off0 * 8, 5)
    local mm = bitutil.get_bits_be(b, off0 * 8 + 5, 6)
    local ss = bitutil.get_bits_be(b, off0 * 8 + 11, 6)
    local y = bitutil.get_bits_be(b, off0 * 8 + 17, 6) + 1990
    local m = bitutil.get_bits_be(b, off0 * 8 + 23, 4)
    local d = bitutil.get_bits_be(b, off0 * 8 + 27, 5)
    if m < 1 or m > 12 or d < 1 or d > 31 then return nil, 0 end
    local sk = time.days_from_civil(y, m, d) * 86400 + hh * 3600 + mm * 60 + ss
    return time.format_datetime(y, m, d, hh, mm, ss), sk
end

local touchngo = {
    id = "touchngo",
    can_parse = function(card)
        local b1 = cardlib.get_block(card, 0, 1)
        return b1 ~= nil and bitutil.equals_hex(b1, TNG_MAGIC)
    end,
    parse = function(card)
        local b0 = cardlib.get_block(card, 0, 0)
        local b2 = cardlib.get_block(card, 0, 2)
        local s1b0 = cardlib.get_block(card, 1, 0)
        local s2b0 = cardlib.get_block(card, 2, 0)
        local s3b0 = cardlib.get_block(card, 3, 0)

        local serial = b0 and bitutil.zero_pad(bitutil.u32_le(b0, 0), 10) or nil
        local bal = s2b0 and bitutil.i32_le(s2b0, 0) or 0
        local txn_cnt = s3b0 and (0xF9FF - bitutil.u32_le(s3b0, 0)) or nil

        local fields = {}
        if b2 then
            local card_no = bitutil.u32_be(b2, 7)
            local partial = "6014640" .. bitutil.zero_pad(card_no, 10)
            fields[#fields + 1] = { label = "Card Number", value = partial .. tostring(bitutil.luhn(partial)), copyable = true }
            local exp = tng_daystamp(b2, 14)
            if exp then fields[#fields + 1] = { label = "Expiry Date", value = exp } end
        end
        if s1b0 then
            local iss = tng_daystamp(s1b0, 14)
            if iss then fields[#fields + 1] = { label = "Issue Date", value = iss } end
        end
        if txn_cnt and txn_cnt >= 0 then
            fields[#fields + 1] = { label = "Transaction Counter", value = tostring(txn_cnt) }
        end

        local trips = {}
        local tng_sectors = {
            { 5, "other", 1, "Toll" },
            { 6, "metro", 1, "Transit" },
            { 7, "topup", -1, "Top-up" },
            { 8, "other", 1, "POS" },
        }
        for _, spec in ipairs(tng_sectors) do
            local hdr = cardlib.get_block(card, spec[1], 0)
            if hdr and not bitutil.is_all_zero(hdr) then
                local ts, sk = tng_timestamp(hdr, 12)
                local amt = bitutil.u16_be(hdr, 10) * spec[3]
                local agency = bitutil.read_ascii(hdr, 2, 4)
                if ts then
                    trips[#trips + 1] = {
                        timestamp = ts,
                        sort_key = sk,
                        mode = spec[2],
                        agency = #agency > 0 and agency or nil,
                        fare = currency.format(amt, "MYR"),
                        note = spec[4],
                    }
                end
            end
        end
        table.sort(trips, function(a, b) return (a.sort_key or 0) > (b.sort_key or 0) end)
        for i = 1, #trips do trips[i].sort_key = nil end

        return {
            title = "Touch 'n Go",
            subtitle = "Malaysia",
            card_number = serial,
            balances = {
                { label = "Balance", value = currency.format(bal, "MYR") },
            },
            fields = fields,
            trips = trips,
        }
    end,
}

-- 3. KomuterLink (Malaysia)
local KOMUTER_MAGIC = "0F0102030405060708090A0B0C0D0E0F"

local function komuter_ts(b, off0)
    local hh = bitutil.get_bits_be(b, off0 * 8, 5)
    local mm = bitutil.get_bits_be(b, off0 * 8 + 5, 6)
    local y = bitutil.get_bits_be(b, off0 * 8 + 17, 6) + 2000
    local m = bitutil.get_bits_be(b, off0 * 8 + 23, 4)
    local d = bitutil.get_bits_be(b, off0 * 8 + 27, 5)
    if m < 1 or m > 12 or d < 1 or d > 31 then return nil, 0 end
    local sk = time.days_from_civil(y, m, d) * 1440 + hh * 60 + mm
    return time.format_datetime(y, m, d, hh, mm), sk
end

local komuterlink = {
    id = "komuterlink",
    can_parse = function(card)
        local b1 = cardlib.get_block(card, 0, 1)
        return b1 ~= nil and bitutil.equals_hex(b1, KOMUTER_MAGIC)
    end,
    parse = function(card)
        local b0 = cardlib.get_block(card, 0, 0)
        local s2b0 = cardlib.get_block(card, 2, 0)
        local serial = b0 and bitutil.zero_pad(bitutil.u32_le(b0, 0), 10) or nil
        local bal = s2b0 and bitutil.i32_le(s2b0, 0) or 0

        local trips = {}
        for _, spec in ipairs({ { 4, -1, "topup" }, { 7, 1, "train" } }) do
            local sb0 = cardlib.get_block(card, spec[1], 0)
            if sb0 and not bitutil.is_all_zero(sb0) then
                local ts, sk = komuter_ts(sb0, 0)
                local amt = bitutil.u16_be(sb0, 10) * spec[2]
                if ts then
                    trips[#trips + 1] = {
                        timestamp = ts,
                        sort_key = sk,
                        mode = spec[3],
                        fare = currency.format(amt, "MYR"),
                    }
                end
            end
        end
        table.sort(trips, function(a, b) return (a.sort_key or 0) > (b.sort_key or 0) end)
        for i = 1, #trips do trips[i].sort_key = nil end

        return {
            title = "KomuterLink",
            subtitle = "Malaysia (KTM Komuter)",
            card_number = serial,
            balances = {
                { label = "Balance", value = currency.format(bal, "MYR") },
            },
            trips = trips,
        }
    end,
}

-- 4. Gautrain (Gauteng, South Africa) - MIFARE Classic 4K
local GAU_HEADER = "B180000006B55C0013AEE4"

local gautrain = {
    id = "gautrain",
    can_parse = function(card)
        if cardlib.sector_count(card) < 40 then return false end
        local b1 = cardlib.get_block(card, 0, 1)
        return b1 ~= nil and bitutil.starts_with_hex(b1, GAU_HEADER)
    end,
    parse = function(card)
        local b0 = cardlib.get_block(card, 0, 0)
        local b1 = cardlib.get_block(card, 0, 1)
        local serial = b0 and bitutil.zero_pad(bitutil.u32_be(b0, 0), 10) or nil
        local exp_days = b1 and bitutil.get_bits_be(b1, 88, 20) or 0

        local best_bal = 0
        local best_txn = -1
        for _, blk in ipairs({ 9, 10 }) do
            local bb = cardlib.get_block(card, 39, blk)
            if bb then
                local txn = bitutil.get_bits_be(bb, 30, 16)
                local raw_signed = bitutil.get_bits_signed_be(bb, 75, 16)
                local val = bit32.bxor(bit32.band(raw_signed, 0xFFFF), 0x8000)
                if val >= 32768 then val = val - 65536 end
                if txn > best_txn then
                    best_txn = txn
                    best_bal = val
                end
            end
        end

        local fields = {}
        local exp = en1545.parse_date(exp_days)
        if exp then
            fields[#fields + 1] = { label = "Expiry Date", value = exp }
        end

        return {
            title = "Gautrain",
            subtitle = "Gauteng, South Africa",
            card_number = serial,
            balances = {
                { label = "Balance", value = currency.format(best_bal, "ZAR") },
            },
            fields = fields,
        }
    end,
}

return { easycard, touchngo, komuterlink, gautrain }
