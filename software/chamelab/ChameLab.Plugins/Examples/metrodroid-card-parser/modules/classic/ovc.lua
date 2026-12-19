-- OV-chipkaart (Netherlands) - MIFARE Classic 4K
-- Reference: Metrodroid OVChipTransitData / OVChipIndex / OVChipTransaction
local bitutil = require("core.bitutil")
local cardlib = require("core.card")
local currency = require("core.currency")
local en1545 = require("core.en1545")

local OVC_HEADER = "840000000603A00013AEE4"

local AGENCIES = {
    [1] = "TLS",
    [2] = "GVB",
    [3] = "Connexxion",
    [4] = "NS",
    [5] = "RET",
    [7] = "Veolia",
    [8] = "Arriva",
    [9] = "Syntus",
    [12] = "HTM",
    [25] = "EBS",
    [26] = "U-OV",
    [27] = "Breng",
    [29] = "Qbuzz",
}

local function parse_index(data)
    if not data or #data < 64 then
        return nil
    end
    local half = math.floor(#data / 2)
    local s1 = bitutil.slice(data, 0, half)
    local s2 = bitutil.slice(data, half, half)
    local id1 = bitutil.get_bits_be(s1, 10, 16)
    local id2 = bitutil.get_bits_be(s2, 10, 16)
    local buf = (id2 > id1) and s2 or s1
    local indexes = bitutil.get_bits_be(buf, 31 * 8, 3)
    return {
        recent_credit = bit32.band(indexes, 0x01) ~= 0,
        recent_sub = bit32.band(indexes, 0x04) ~= 0,
        recent_info = bit32.band(bit32.rshift(buf[4], 5), 0x01) ~= 0,
    }
end

local function parse_txn(data)
    if not data or #data < 32 or bitutil.is_all_zero(data) then
        return nil
    end
    local valid = bitutil.get_bits_be(data, 0, 28)
    if valid == 0 then
        return nil
    end
    local days = bitutil.get_bits_be(data, 28, 14)
    local mins = bitutil.get_bits_be(data, 42, 11)
    if days == 0 or mins >= 1440 then
        return nil
    end
    local transfer = bitutil.get_bits_be(data, 53, 3)
    local company = bitutil.get_bits_be(data, 56, 16)
    local station = bitutil.get_bits_be(data, 88, 16)
    local amount = bitutil.get_bits_be(data, 132, 16)
    local mode = "other"
    if transfer == 1 then
        mode = "topup"
    elseif company == 4 then
        mode = "train"
    elseif company == 2 or company == 5 then
        mode = "metro"
    end
    return {
        timestamp = en1545.parse_datetime(days, mins),
        sort_key = days * 1440 + mins,
        mode = mode,
        agency = AGENCIES[company] or ("Agency #" .. tostring(company)),
        from = station > 0 and ("Station #" .. tostring(station)) or nil,
        fare = amount > 0 and currency.format(transfer == 1 and -amount or amount, "EUR") or nil,
    }
end

local M = {
    id = "ovc",
}

function M.can_parse(card)
    if cardlib.sector_count(card) < 40 then
        return false
    end
    local b1 = cardlib.get_block(card, 0, 1)
    if not b1 or #b1 < 11 then
        return false
    end
    return bitutil.starts_with_hex(b1, OVC_HEADER)
end

function M.parse(card)
    local b1 = cardlib.get_block(card, 0, 1)
    local b2 = cardlib.get_block(card, 0, 2)
    local exp_days = b1 and bitutil.get_bits_be(b1, 88, 20) or 0
    local card_type = b2 and bitutil.get_bits_be(b2, 20, 4) or 0

    local idx_data = cardlib.read_blocks(card, 39, 11, 4)
    local index = parse_index(idx_data)

    local credit_val = nil
    local banned = false
    if index then
        local cblk = cardlib.get_block(card, 39, index.recent_credit and 10 or 9)
        if cblk then
            local banbits = bitutil.get_bits_be(cblk, 0, 9)
            banned = (bit32.band(banbits, 0xC0) == 0xC0)
            local raw_signed = bitutil.get_bits_signed_be(cblk, 77, 16)
            -- Matches Metrodroid: getBitsFromBufferSigned(77, 16) xor 0x7fff.inv()
            credit_val = bit32.bxor(bit32.band(raw_signed, 0xFFFF), 0x8000)
            if credit_val >= 32768 then
                credit_val = credit_val - 65536
            end
        end
    end

    local trips = {}
    for tid = 0, 27 do
        local sec = 35 + math.floor(tid / 7)
        local blk = (tid % 7) * 2
        local tdata = cardlib.read_blocks(card, sec, blk, 2)
        local t = parse_txn(tdata)
        if t then
            trips[#trips + 1] = t
        end
    end
    table.sort(trips, function(a, b) return (a.sort_key or 0) > (b.sort_key or 0) end)
    for i = 1, #trips do
        trips[i].sort_key = nil
    end

    local balances = {}
    if credit_val ~= nil then
        balances[1] = {
            label = (card_type == 2) and "Personal Balance" or "Anonymous Balance",
            value = currency.format(credit_val, "EUR"),
            note = exp_days > 0 and ("Expires " .. (en1545.parse_date(exp_days) or "")) or nil,
        }
    end

    local fields = {
        { label = "Card Type", value = (card_type == 2) and "Personal" or "Anonymous" },
        { label = "Banned", value = banned and "Yes" or "No" },
    }
    local exp_str = en1545.parse_date(exp_days)
    if exp_str then
        fields[#fields + 1] = { label = "Expiry Date", value = exp_str }
    end

    return {
        title = "OV-chipkaart",
        subtitle = "Netherlands",
        balances = balances,
        fields = fields,
        trips = trips,
    }
end

return { M }
