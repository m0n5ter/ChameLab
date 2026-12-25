-- Currency formatting from minor units (or integer units for zero-decimal currencies)
local M = {}

local DIVISORS = {
    GBP = 100,
    USD = 100,
    EUR = 100,
    BRL = 100,
    AUD = 100,
    NZD = 100,
    CAD = 100,
    UAH = 100,
    GEL = 100,
    PLN = 100,
    SEK = 100,
    NOK = 100,
    DKK = 100,
    MYR = 100,
    ZAR = 100,
    CNY = 100,
    HKD = 100,
    SGD = 100,
    THB = 100,
    AED = 100,
    TRY = 100,
    CHF = 100,
    CLP = 1,
    TWD = 1,
    JPY = 1,
    KRW = 1,
    XXX = 100,
}

function M.format(amount, code, divisor_override)
    if amount == nil then
        return nil
    end
    code = code or "XXX"
    local div = divisor_override or DIVISORS[code] or 100
    local sign = ""
    local abs_val = amount
    if abs_val < 0 then
        sign = "-"
        abs_val = -abs_val
    end
    if div == 1 then
        return string.format("%s%.0f %s", sign, abs_val, code)
    elseif div == 10 then
        local whole = math.floor(abs_val / 10)
        local frac = abs_val % 10
        return string.format("%s%d.%d %s", sign, whole, frac, code)
    else
        local whole = math.floor(abs_val / div)
        local frac = math.floor(abs_val % div)
        return string.format("%s%d.%02d %s", sign, whole, frac, code)
    end
end

return M
