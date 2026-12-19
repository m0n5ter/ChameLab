-- EN 1545 date/time helpers used by European MIFARE Classic & Ultralight cards
local bitutil = require("core.bitutil")
local time = require("core.time")

local M = {}

-- EN 1545 standard date: days since 1997-01-01
function M.parse_date(days)
    if not days or days == 0 then
        return nil
    end
    return time.days_to_date(time.EPOCH_1997, days)
end

-- EN 1545 date + minutes since 1997-01-01
function M.parse_datetime(days, mins)
    if not days or days == 0 then
        return nil
    end
    return time.day_minute_to_datetime(time.EPOCH_1997, days, mins or 0)
end

-- EN 1545 date + minutes since 2000-01-01 (used by RKF)
function M.parse_date_2000(days)
    if not days or days == 0 then
        return nil
    end
    return time.days_to_date(time.EPOCH_2000, days)
end

function M.parse_datetime_2000(days, mins)
    if not days or days == 0 then
        return nil
    end
    return time.day_minute_to_datetime(time.EPOCH_2000, days, mins or 0)
end

-- EN 1545 packed date: 7-bit year (+1997 or +2000), 4-bit month, 5-bit day (16 bits)
function M.parse_date_packed(val, base_year)
    if not val or val == 0 then
        return nil
    end
    base_year = base_year or 2000
    local y = bitutil.get_bits_int(val, 9, 7) + base_year
    local m = bitutil.get_bits_int(val, 5, 4)
    local d = bitutil.get_bits_int(val, 0, 5)
    return time.format_date(y, m, d)
end

-- EN 1545 11-bit packed time: 5-bit hour, 6-bit minute
function M.parse_time_packed11(val)
    local h = bitutil.get_bits_int(val, 6, 5)
    local m = bitutil.get_bits_int(val, 0, 6)
    return h, m
end

-- EN 1545 BCD date (YYYYMMDD in 32 bits)
function M.parse_date_bcd(bytes, bit_off)
    local raw = bitutil.get_bits_be(bytes, bit_off, 32)
    if raw == 0 then
        return nil
    end
    local d1 = bitutil.get_bits_int(raw, 28, 4)
    local d2 = bitutil.get_bits_int(raw, 24, 4)
    local d3 = bitutil.get_bits_int(raw, 20, 4)
    local d4 = bitutil.get_bits_int(raw, 16, 4)
    local m1 = bitutil.get_bits_int(raw, 12, 4)
    local m2 = bitutil.get_bits_int(raw, 8, 4)
    local day1 = bitutil.get_bits_int(raw, 4, 4)
    local day2 = bitutil.get_bits_int(raw, 0, 4)
    local y = d1 * 1000 + d2 * 100 + d3 * 10 + d4
    local m = m1 * 10 + m2
    local d = day1 * 10 + day2
    return time.format_date(y, m, d)
end

return M
