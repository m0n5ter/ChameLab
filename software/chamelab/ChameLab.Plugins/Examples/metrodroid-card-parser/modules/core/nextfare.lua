-- Shared Cubic Nextfare MIFARE Classic parser base
-- Reference: Metrodroid NextfareTransitData / Nextfare*Record
local bitutil = require("core.bitutil")
local cardlib = require("core.card")
local currency = require("core.currency")
local time = require("core.time")

local M = {}

M.MANUFACTURER_HEX = "16181A1B1C1D1E1F"

function M.has_manufacturer_magic(card)
    local b1 = cardlib.get_block(card, 0, 1)
    if not b1 or #b1 < 16 then
        return false
    end
    local mfg = bitutil.slice(b1, 1, 8)
    return bitutil.equals_hex(mfg, M.MANUFACTURER_HEX)
end

function M.get_system_code(card)
    local b1 = cardlib.get_block(card, 0, 1)
    if not b1 or #b1 < 16 then
        return nil
    end
    return bitutil.slice(b1, 9, 6)
end

function M.format_serial(serial_num)
    local base = "0160" .. bitutil.zero_pad(serial_num, 11)
    local luhn = bitutil.luhn(base)
    return bitutil.group_string(base .. tostring(luhn), " ", 4, 4, 4, 4)
end

function M.unpack_date(bytes, off0)
    local ts = bitutil.u32_le(bytes, off0)
    local minute = bitutil.get_bits_int(ts, 16, 11)
    local year = bitutil.get_bits_int(ts, 9, 7) + 2000
    local month = bitutil.get_bits_int(ts, 5, 4)
    local day = bitutil.get_bits_int(ts, 0, 5)
    if minute > 1440 or month < 1 or month > 12 or day < 1 or day > 31 then
        return nil, 0
    end
    local sort_key = time.days_from_civil(year, month, day) * 1440 + minute
    return time.format_datetime(year, month, day, math.floor(minute / 60), minute % 60), sort_key
end

local IGNORE_TXN_TYPES = {
    [ 0x71 ] = true,
    [ 0x79 ] = true,
    [ 0x89 ] = true,
}

local function parse_balance_record(b)
    if not b or bitutil.is_all_zero(b) then
        return nil
    end
    local version = b[14]
    local bal = bitutil.u16_le(b, 2)
    if bit32.band(bal, 0x8000) ~= 0 then
        bal = -bit32.band(bal, 0x7FFF)
    elseif bit32.band(b[2], 0x80) ~= 0 then
        bal = -bal
    end
    return {
        version = version,
        balance = bal,
        has_pass = (b[8] ~= 0),
    }
end

local function parse_config_record(b)
    if not b or bitutil.is_all_zero(b) then
        return nil
    end
    local expiry = M.unpack_date(b, 4)
    local ticket_type = bitutil.u16_le(b, 8)
    return {
        expiry = expiry,
        ticket_type = ticket_type,
    }
end

local function parse_topup_record(b)
    if not b or bitutil.is_all_zero(b, 2, 6) then
        return nil
    end
    local ts, sort_key = M.unpack_date(b, 2)
    if not ts then
        return nil
    end
    return {
        timestamp = ts,
        sort_key = sort_key,
        credit = bit32.band(bitutil.u16_le(b, 6), 0x7FFF),
        station = bitutil.u16_le(b, 12),
        is_automatic = (b[1] == 0x31),
    }
end

local function parse_pass_record(b)
    if not b or bitutil.u32_be(b, 2) == 0 then
        return nil
    end
    local version = b[14]
    if version == 0 then
        return nil
    end
    local ts = M.unpack_date(b, 2)
    return {
        version = version,
        timestamp = ts,
    }
end

local function parse_txn_record(b)
    if not b or bitutil.is_all_zero(b, 1, 8) then
        return nil
    end
    local head = b[1]
    if IGNORE_TXN_TYPES[head] then
        return nil
    end
    local ts, sort_key = M.unpack_date(b, 2)
    if not ts then
        return nil
    end
    local mode = b[2]
    local jf = bitutil.u16_le(b, 5)
    local journey = bit32.rshift(jf, 5)
    local is_cont = bit32.band(jf, 0x10) ~= 0
    local value = bitutil.u16_le(b, 7)
    if value > 0x8000 then
        value = -bit32.band(value, 0x7FFF)
    end
    local station = bitutil.u16_le(b, 12)
    return {
        head = head,
        is_sale = (head == 0x41),
        timestamp = ts,
        sort_key = sort_key,
        mode = mode,
        journey = journey,
        is_continuation = is_cont,
        value = value,
        station = station,
    }
end

function M.parse(card, opts)
    opts = opts or {}
    local curr = opts.currency or "XXX"
    local merge_journeys = opts.merge_journeys
    if merge_journeys == nil then
        merge_journeys = true
    end

    local b0 = cardlib.get_block(card, 0, 0)
    local b1 = cardlib.get_block(card, 0, 1)
    local b2 = cardlib.get_block(card, 0, 2)
    local serial_num = b0 and bitutil.u32_le(b0, 0) or 0
    local sys_code = b1 and bitutil.slice(b1, 9, 6) or nil

    local balances = {}
    for blk = 0, 1 do
        local rec = parse_balance_record(cardlib.get_block(card, 1, blk))
        if rec then
            balances[#balances + 1] = rec
        end
    end
    table.sort(balances, function(a, b) return a.version > b.version end)
    local active_bal = balances[1]
    if #balances == 2 and balances[1].version >= 240 and balances[2].version <= 10 then
        active_bal = balances[2]
    end
    local bal_value = active_bal and active_bal.balance or 0

    local cfg = parse_config_record(cardlib.get_block(card, 1, 2))

    local trips = {}
    for blk = 0, 2 do
        local topup = parse_topup_record(cardlib.get_block(card, 2, blk))
        if topup then
            trips[#trips + 1] = {
                timestamp = topup.timestamp,
                sort_key = topup.sort_key,
                mode = "topup",
                fare = currency.format(-topup.credit, curr),
                from = topup.station > 0 and ("Station #" .. tostring(topup.station)) or nil,
                note = topup.is_automatic and "Auto top-up" or "Top-up",
            }
        end
    end

    local passes = {}
    for blk = 0, 2 do
        local pr = parse_pass_record(cardlib.get_block(card, 3, blk))
        if pr then
            passes[#passes + 1] = pr
        end
    end
    table.sort(passes, function(a, b) return a.version > b.version end)

    local taps = {}
    for sec = 5, 8 do
        for blk = 0, 2 do
            local tr = parse_txn_record(cardlib.get_block(card, sec, blk))
            if tr then
                taps[#taps + 1] = tr
            end
        end
    end
    table.sort(taps, function(a, b)
        if a.journey == b.journey then
            return a.sort_key < b.sort_key
        end
        return a.journey < b.journey
    end)

    local i = 1
    while i <= #taps do
        local t1 = taps[i]
        local cost = -t1.value
        local end_st = nil
        local note = t1.is_continuation and "Transfer" or nil
        if merge_journeys and i < #taps then
            local t2 = taps[i + 1]
            if (not t1.is_sale) and (not t2.is_sale) and t1.journey == t2.journey and t1.mode == t2.mode then
                cost = cost - t2.value
                end_st = t2.station
                i = i + 1
            end
        end
        local mode_str = opts.map_mode and opts.map_mode(t1.mode) or "other"
        trips[#trips + 1] = {
            timestamp = t1.timestamp,
            sort_key = t1.sort_key,
            mode = mode_str,
            from = t1.station > 0 and ("Station #" .. tostring(t1.station)) or nil,
            to = end_st and end_st > 0 and ("Station #" .. tostring(end_st)) or nil,
            fare = currency.format(cost, curr),
            note = note,
        }
        i = i + 1
    end

    table.sort(trips, function(a, b) return (a.sort_key or 0) > (b.sort_key or 0) end)
    for idx = 1, #trips do
        trips[idx].sort_key = nil
    end

    local subscriptions = {}
    if active_bal and active_bal.has_pass then
        subscriptions[#subscriptions + 1] = {
            name = "Travel Pass",
            status = "Available",
        }
    end
    if passes[1] then
        subscriptions[#subscriptions + 1] = {
            name = "Travel Pass",
            valid_to = passes[1].timestamp,
            status = "Active",
        }
    end

    local fields = {}
    if cfg then
        local ticket_name = opts.ticket_class and opts.ticket_class(cfg.ticket_type) or ("Class " .. tostring(cfg.ticket_type))
        fields[#fields + 1] = { label = "Ticket Class", value = ticket_name }
        if cfg.expiry then
            fields[#fields + 1] = { label = "Expiry", value = cfg.expiry }
        end
    end
    if sys_code then
        fields[#fields + 1] = { label = "System Code", value = bitutil.to_hex(sys_code), copyable = true }
    end
    if b2 and not bitutil.is_all_zero(b2) then
        fields[#fields + 1] = { label = "Block 2", value = bitutil.to_hex(b2), copyable = true }
    end

    return {
        title = opts.title or "Nextfare",
        subtitle = opts.subtitle or "Cubic Nextfare",
        card_number = M.format_serial(serial_num),
        balances = {
            {
                label = "Balance",
                value = currency.format(bal_value, curr),
                note = cfg and cfg.expiry and ("Expires " .. cfg.expiry) or nil,
            },
        },
        fields = fields,
        subscriptions = subscriptions,
        trips = trips,
    }
end

return M
