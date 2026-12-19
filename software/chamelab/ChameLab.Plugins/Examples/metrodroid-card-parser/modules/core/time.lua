-- Pure Lua date/time utilities (proleptic Gregorian civil calendar)
local M = {}

-- Howard Hinnant's civil calendar algorithms (days since 1970-01-01)
function M.days_from_civil(y, m, d)
    if m <= 2 then
        y = y - 1
    end
    local era = math.floor(y / 400)
    local yoe = y - era * 400
    local mp = m + (m > 2 and -3 or 9)
    local doy = math.floor((153 * mp + 2) / 5) + d - 1
    local doe = yoe * 365 + math.floor(yoe / 4) - math.floor(yoe / 100) + doy
    return era * 146097 + doe - 719468
end

function M.civil_from_days(z)
    z = z + 719468
    local era = math.floor(z / 146097)
    local doe = z - era * 146097
    local yoe = math.floor((doe - math.floor(doe / 1460) + math.floor(doe / 36524) - math.floor(doe / 146096)) / 365)
    local y = yoe + era * 400
    local doy = doe - (365 * yoe + math.floor(yoe / 4) - math.floor(yoe / 100))
    local mp = math.floor((5 * doy + 2) / 153)
    local d = doy - math.floor((153 * mp + 2) / 5) + 1
    local m = mp + (mp < 10 and 3 or -9)
    if m <= 2 then
        y = y + 1
    end
    return y, m, d
end

M.EPOCH_1970 = 0
M.EPOCH_1980 = M.days_from_civil(1980, 1, 1)
M.EPOCH_1997 = M.days_from_civil(1997, 1, 1)
M.EPOCH_2000 = M.days_from_civil(2000, 1, 1)
M.EPOCH_2003 = M.days_from_civil(2003, 1, 1)
M.EPOCH_2010 = M.days_from_civil(2010, 1, 1)

function M.format_date(y, m, d)
    if not y or not m or not d or m < 1 or m > 12 or d < 1 or d > 31 then
        return nil
    end
    return string.format("%04d-%02d-%02d", y, m, d)
end

function M.format_datetime(y, m, d, hh, mm, ss)
    if not y or not m or not d or m < 1 or m > 12 or d < 1 or d > 31 then
        return nil
    end
    hh = hh or 0
    mm = mm or 0
    if ss ~= nil then
        return string.format("%04d-%02d-%02d %02d:%02d:%02d", y, m, d, hh, mm, ss)
    end
    return string.format("%04d-%02d-%02d %02d:%02d", y, m, d, hh, mm)
end

function M.days_to_date(epoch_days, days)
    local y, m, d = M.civil_from_days(epoch_days + days)
    return M.format_date(y, m, d)
end

function M.day_minute_to_datetime(epoch_days, days, minutes)
    local total_days = epoch_days + days + math.floor(minutes / 1440)
    local rem_min = minutes % 1440
    local y, m, d = M.civil_from_days(total_days)
    return M.format_datetime(y, m, d, math.floor(rem_min / 60), rem_min % 60)
end

function M.mins_to_datetime(epoch_days, total_minutes)
    local days = math.floor(total_minutes / 1440)
    local rem = total_minutes % 1440
    local y, m, d = M.civil_from_days(epoch_days + days)
    return M.format_datetime(y, m, d, math.floor(rem / 60), rem % 60)
end

function M.secs_to_datetime(epoch_days, total_seconds, tz_offset_mins)
    local adj = total_seconds + (tz_offset_mins or 0) * 60
    local days = math.floor(adj / 86400)
    local rem = adj % 86400
    local y, m, d = M.civil_from_days(epoch_days + days)
    local hh = math.floor(rem / 3600)
    local mm = math.floor((rem % 3600) / 60)
    local ss = rem % 60
    return M.format_datetime(y, m, d, hh, mm, ss)
end

function M.add_days(y, m, d, delta_days)
    local z = M.days_from_civil(y, m, d) + delta_days
    return M.civil_from_days(z)
end

return M
