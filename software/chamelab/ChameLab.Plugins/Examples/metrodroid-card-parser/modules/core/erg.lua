-- Shared ERG / Videlli / Vix MIFARE Classic parser base
-- Reference: Metrodroid ErgTransitData
local bitutil = require("core.bitutil")
local cardlib = require("core.card")
local currency = require("core.currency")
local time = require("core.time")

local M = {}

M.SIGNATURE_HEX = "32320000000101"

function M.has_signature(card)
    local b1 = cardlib.get_block(card, 0, 1)
    if not b1 or #b1 < 7 then
        return false
    end
    return bitutil.starts_with_hex(b1, M.SIGNATURE_HEX)
end

function M.get_metadata(card)
    local b2 = cardlib.get_block(card, 0, 2)
    if not b2 or #b2 < 11 then
        return nil
    end
    return {
        agency_id = bitutil.u16_be(b2, 2),
        epoch_days = bitutil.u16_be(b2, 5),
        card_serial = bitutil.slice(b2, 7, 4),
    }
end

local function parse_index(card, sector)
    local b0 = cardlib.get_block(card, sector, 0)
    local b1 = cardlib.get_block(card, sector, 1)
    local b2 = cardlib.get_block(card, sector, 2)
    if not b0 or not b1 or not b2 then
        return nil
    end
    local allocs = {}
    local o = 6
    for x = 3, 15 do
        allocs[o + x] = b0[x + 1]
    end
    o = o + 16
    for i = 0, 15 do
        allocs[o + i] = b1[i + 1]
    end
    o = o + 16
    for i = 0, 9 do
        allocs[o + i] = b2[i + 1]
    end
    return {
        version = bitutil.u16_be(b0, 1),
        allocations = allocs,
    }
end

function M.parse(card, opts)
    opts = opts or {}
    local curr = opts.currency or "XXX"
    local meta = M.get_metadata(card)
    if not meta then
        return nil
    end

    local idx1 = parse_index(card, 1)
    local idx2 = parse_index(card, 2)
    local active_idx = idx1
    if idx2 and (not idx1 or idx2.version > idx1.version) then
        active_idx = idx2
    end

    local balance = 0
    local trips = {}
    if active_idx then
        local max_sec = math.min(cardlib.sector_count(card) - 1, 15)
        for sec = 3, max_sec do
            for blk = 0, 2 do
                local b = cardlib.get_block(card, sec, blk)
                if b then
                    local rtype = active_idx.allocations[sec * 3 + blk] or 0
                    if rtype == 0x03 then
                        if b[8] == 0 and b[9] == 0 then
                            balance = bitutil.u32_be(b, 11)
                        end
                    elseif rtype >= 0x14 and rtype <= 0x1D then
                        local kind = b[4]
                        if kind == 0x09 or kind == 0x0D or kind == 0x08 or kind == 0x02 then
                            local is_credit = (kind == 0x08)
                            local day = bitutil.get_bits_be(b, 32, 20)
                            local minute = bitutil.get_bits_be(b, 52, 12)
                            local val = bitutil.u32_be(b, 8)
                            if minute <= 1440 then
                                local ts = time.day_minute_to_datetime(time.EPOCH_2000, meta.epoch_days + day, minute)
                                local mode = is_credit and "topup" or (opts.default_mode or "other")
                                local fare = is_credit and -val or val
                                trips[#trips + 1] = {
                                    timestamp = ts,
                                    sort_key = (meta.epoch_days + day) * 1440 + minute,
                                    mode = mode,
                                    fare = currency.format(fare, curr),
                                }
                            end
                        end
                    end
                end
            end
        end
    end

    table.sort(trips, function(a, b) return (a.sort_key or 0) > (b.sort_key or 0) end)
    for i = 1, #trips do
        trips[i].sort_key = nil
    end

    local serial = opts.format_serial and opts.format_serial(meta.card_serial) or bitutil.to_hex(meta.card_serial)
    local epoch_str = time.days_to_date(time.EPOCH_2000, meta.epoch_days)
    local fields = {
        { label = "Agency ID", value = string.format("0x%04X", meta.agency_id) },
    }
    if epoch_str then
        fields[#fields + 1] = { label = "Card Epoch", value = epoch_str }
    end

    return {
        title = opts.title or "ERG",
        subtitle = opts.subtitle or "ERG / Vix Transit Card",
        card_number = serial,
        balances = {
            { label = "Balance", value = currency.format(balance, curr) },
        },
        fields = fields,
        trips = trips,
    }
end

return M
