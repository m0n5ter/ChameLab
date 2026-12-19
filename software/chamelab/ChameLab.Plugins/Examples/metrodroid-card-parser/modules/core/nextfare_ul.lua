-- Shared Cubic Nextfare MIFARE Ultralight parser base (Compass, Ventra, generic)
local bitutil = require("core.bitutil")
local cardlib = require("core.card")
local currency = require("core.currency")
local time = require("core.time")

local M = {}

function M.get_serial(card)
    local p0 = cardlib.get_page(card, 0)
    local p1 = cardlib.get_page(card, 1)
    if not p0 or not p1 then
        return nil
    end
    local hi = bitutil.u16_be(p0, 1)
    local lo = bitutil.u32_be(p1, 0)
    local uid = hi * 4294967296 + lo
    local serial = uid + 1000000000000000
    local s = string.format("%.0f", serial)
    local luhn = bitutil.luhn(s)
    return bitutil.group_string(s .. tostring(luhn), " ", 4, 4, 4, 4, 4)
end

function M.parse_datetime(base_date, date_off, mins)
    local y = bit32.rshift(base_date, 9) + 2000
    local m = bit32.band(bit32.rshift(base_date, 5), 0x0F)
    local d = bit32.band(base_date, 0x1F)
    if m < 1 or m > 12 or d < 1 or d > 31 then
        return nil
    end
    local base_days = time.days_from_civil(y, m, d)
    return time.day_minute_to_datetime(0, base_days - (date_off or 0), mins or 0)
end

local function seq_greater(a, b)
    return bit32.band(a - b, 0x7F) < 0x3F
end

local function parse_txn(raw, base_date)
    if not raw or bitutil.is_all_zero(raw, 0, 12) then
        return nil
    end
    local time_field = bitutil.u16_le(raw, 0)
    local rec_type = bit32.band(time_field, 0x1F)
    local mins = bit32.rshift(time_field, 5)
    local date_off = raw[3]
    local seq_field = bitutil.u24_le(raw, 4)
    local seq_no = bit32.band(seq_field, 0x7F)
    local balance = bit32.band(bit32.rshift(seq_field, 5), 0x7FF)
    local expiry = raw[9]
    local location = bitutil.u16_le(raw, 9)
    local route = raw[12]
    return {
        record_type = rec_type,
        timestamp = M.parse_datetime(base_date, date_off, mins),
        seq_no = seq_no,
        balance = balance,
        expiry = expiry,
        location = location,
        route = route,
    }
end

function M.parse(card, opts)
    opts = opts or {}
    local p4 = cardlib.get_page(card, 4)
    local p5 = cardlib.get_page(card, 5)
    local p7 = cardlib.get_page(card, 7)
    if not p4 or not p5 or not p7 then
        return nil
    end
    local base_date = bit32.bor(bit32.lshift(p5[1], 8), p4[4])
    local ticket_type = (p4[2] == 8) and "Concession" or "Regular"
    local product_code = bit32.band(p5[3], 0x7F)
    local machine_code = bitutil.u16_le(p7, 0)

    local txns = {}
    for _, start_page in ipairs({ 8, 12 }) do
        local raw = cardlib.read_pages(card, start_page, 4)
        local t = parse_txn(raw, base_date)
        if t then
            txns[#txns + 1] = t
        end
    end

    local latest = nil
    for _, t in ipairs(txns) do
        if not latest or seq_greater(t.seq_no, latest.seq_no) then
            latest = t
        end
    end

    local curr = opts.currency or "XXX"
    local bal = latest and latest.balance or 0
    local exp_str = latest and M.parse_datetime(base_date, latest.expiry, 0) or nil

    local trips = {}
    for _, t in ipairs(txns) do
        local mode = "other"
        if opts.is_bus and opts.is_bus(t.route) then
            mode = "bus"
        elseif t.record_type == 2 or t.record_type == 4 or t.record_type == 6 then
            mode = "train"
        end
        trips[#trips + 1] = {
            timestamp = t.timestamp,
            mode = mode,
            line = string.format("0x%02X", t.route),
            from = t.location > 0 and ("Station #" .. tostring(t.location)) or nil,
        }
    end

    local prod_name = opts.product_names and opts.product_names[product_code] or string.format("0x%02X", product_code)
    local fields = {
        { label = "Ticket Type", value = ticket_type },
        { label = "Product", value = prod_name },
        { label = "Machine Code", value = string.format("0x%04X", machine_code) },
    }

    return {
        title = opts.title or "Nextfare Ultralight",
        subtitle = opts.subtitle or "Cubic Nextfare Ultralight",
        card_number = M.get_serial(card),
        balances = {
            {
                label = "Balance",
                value = currency.format(bal, curr),
                note = exp_str and ("Expires " .. exp_str) or nil,
            },
        },
        fields = fields,
        trips = trips,
    }
end

return M
