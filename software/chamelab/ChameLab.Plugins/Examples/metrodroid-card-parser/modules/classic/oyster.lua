-- Oyster (Transport for London, UK) - MIFARE Classic
-- Reference: Metrodroid OysterTransitData / OysterPurse / OysterTransaction / OysterRefill
local bitutil = require("core.bitutil")
local cardlib = require("core.card")
local currency = require("core.currency")
local time = require("core.time")

local MAGIC_BLOCK_1 = "964142434445464748494A4B4C4D0101"

local function parse_timestamp(buf, bit_off)
    local day = bitutil.get_bits_le(buf, bit_off, 15)
    local minute = bitutil.get_bits_le(buf, bit_off + 15, 11)
    if day == 0 or minute >= 1440 then
        return nil, 0
    end
    return time.day_minute_to_datetime(time.EPOCH_1980, day, minute), day * 1440 + minute
end

local function parse_purse(rec)
    if not rec or #rec < 16 or bitutil.is_all_zero(rec) then
        return nil
    end
    return {
        subseq = bitutil.get_bits_be(rec, 4, 4),
        seq = rec[2],
        value = bitutil.get_bits_signed_le(rec, 25, 15),
    }
end

local M = {
    id = "oyster",
}

function M.can_parse(card)
    local b1 = cardlib.get_block(card, 0, 1)
    local b2 = cardlib.get_block(card, 0, 2)
    if not b1 or not b2 then
        return false
    end
    return bitutil.equals_hex(b1, MAGIC_BLOCK_1) and bitutil.is_all_ff(b2)
end

function M.parse(card)
    local s1b0 = cardlib.get_block(card, 1, 0)
    local serial = s1b0 and bitutil.zero_pad(bitutil.u32_le(s1b0, 1), 10) or nil

    local pa = parse_purse(cardlib.get_block(card, 1, 1))
    local pb = parse_purse(cardlib.get_block(card, 1, 2))
    local purse = pa
    if pb and (not pa or pb.seq > pa.seq or (pb.seq == pa.seq and pb.subseq > pa.subseq)) then
        purse = pb
    end

    local trips = {}
    -- Refills in sector 5
    for blk = 0, 2 do
        local rec = cardlib.get_block(card, 5, blk)
        if rec and not bitutil.is_all_zero(rec) then
            local ts, sort_key = parse_timestamp(rec, 0)
            local amt = bitutil.get_bits_le(rec, 74, 14)
            if ts and amt > 0 then
                trips[#trips + 1] = {
                    timestamp = ts,
                    sort_key = sort_key,
                    mode = "topup",
                    fare = currency.format(-amt, "GBP"),
                    note = "Top-up",
                }
            end
        end
    end

    -- Transactions in sectors 9..13
    for sec = 9, 13 do
        for blk = 0, 2 do
            if not (sec == 9 and blk == 0) then
                local rec = cardlib.get_block(card, sec, blk)
                if rec and not bitutil.is_all_zero(rec) then
                    local ts, sort_key = parse_timestamp(rec, 6)
                    if ts then
                        trips[#trips + 1] = {
                            timestamp = ts,
                            sort_key = sort_key,
                            mode = "metro",
                        }
                    end
                end
            end
        end
    end

    table.sort(trips, function(a, b) return (a.sort_key or 0) > (b.sort_key or 0) end)
    for i = 1, #trips do
        trips[i].sort_key = nil
    end

    local balances = {}
    if purse then
        balances[1] = { label = "Pay As You Go", value = currency.format(purse.value, "GBP") }
    end

    return {
        title = "Oyster",
        subtitle = "London, UK (Transport for London)",
        card_number = serial,
        balances = balances,
        trips = trips,
    }
end

return { M }
