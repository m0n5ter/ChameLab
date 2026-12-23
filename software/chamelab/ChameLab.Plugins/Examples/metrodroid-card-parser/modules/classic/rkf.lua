-- RKF (Nordics: SLaccess, Rejsekort, Vasttrafikkortet, Jojo) - MIFARE Classic
-- Reference: Metrodroid RkfTransitData
local bitutil = require("core.bitutil")
local cardlib = require("core.card")
local currency = require("core.currency")
local en1545 = require("core.en1545")
local hash = require("core.hash")

local RKF_HASHES = {
    "b9ae9b2f6855aa199b4af7bdc130ba1c",
    "2107bb612627fb1dfe57348fea8a8b58",
    "f40bb9394d94c7040c1dd19997b4f5e8",
}

local ISSUERS = {
    [ 0x65 ] = { name = "SLaccess", subtitle = "Stockholm, Sweden", curr = "SEK" },
    [ 0x66 ] = { name = "Vasttrafikkortet", subtitle = "Gothenburg, Sweden", curr = "SEK" },
    [ 0x6B ] = { name = "Jojo", subtitle = "Skane, Sweden", curr = "SEK" },
    [ 0xC8 ] = { name = "Rejsekort", subtitle = "Denmark", curr = "DKK" },
    [ 0xC9 ] = { name = "Rejsekort", subtitle = "Denmark", curr = "DKK" },
}

local CURRENCY_CODES = {
    [ 0x00 ] = "SEK",
    [ 0x01 ] = "SEK",
    [ 0x02 ] = "NOK",
    [ 0x03 ] = "DKK",
    [ 0x04 ] = "EUR",
}

local STATUS_NAMES = {
    [ 0x01 ] = "OK",
    [ 0x21 ] = "Action pending",
    [ 0x3F ] = "Temporarily disabled",
    [ 0x58 ] = "Not OK",
}

local function format_serial(aid, hw_serial, cust_num)
    if aid == 0xC8 or aid == 0xC9 then
        local main = "30843" .. bitutil.zero_pad(cust_num, 10)
        local luhn = bitutil.luhn(main)
        return bitutil.group_string(main .. tostring(luhn), " ", 6, 3, 3, 3, 1)
    elseif aid == 0x65 then
        return bitutil.group_string(bitutil.zero_pad(hw_serial, 10), " ", 5, 5)
    elseif aid == 0x66 then
        local main = bitutil.zero_pad(hw_serial, 10)
        local all = "2401" .. main .. tostring(bitutil.luhn(main))
        return bitutil.group_string(all, " ", 4, 4, 6)
    end
    return string.format("%.0f", hw_serial)
end

local M = {
    id = "rkf",
}

function M.can_parse(card)
    local trailer = cardlib.get_trailer(card, 0)
    if not trailer then
        return false
    end
    return hash.check_sector_key_hash(trailer, "rkf", RKF_HASHES) ~= nil
end

function M.parse(card)
    local b0 = cardlib.get_block(card, 0, 0)
    local tcci = cardlib.get_block(card, 0, 1)
    if not b0 or not tcci then
        return nil
    end

    local hw_serial = bitutil.u32_le(b0, 0)
    local aid = bitutil.get_bits_le(tcci, 8, 12)
    local status = bitutil.get_bits_le(tcci, 72, 8)
    local exp_days = bitutil.get_bits_le(tcci, 50, 14)
    local curr_idx = bitutil.get_bits_le(tcci, 64, 4)

    local info = ISSUERS[aid]
    local curr = (info and info.curr) or CURRENCY_CODES[curr_idx] or "SEK"

    local cust_num = 0
    local s1b0 = cardlib.get_block(card, 1, 0)
    if s1b0 and s1b0[1] == 0xA2 then
        cust_num = bitutil.get_bits_le(s1b0, 24, 34)
    end

    -- Scan sectors for TCPU (purse) records (tag 0x85)
    local balances = {}
    local max_sec = math.min(cardlib.sector_count(card) - 1, 15)
    for sec = 1, max_sec do
        local sb0 = cardlib.get_block(card, sec, 0)
        if sb0 and sb0[1] == 0x85 then
            local sb1 = cardlib.get_block(card, sec, 1)
            local sb2 = cardlib.get_block(card, sec, 2)
            local latest_bal = nil
            local latest_txn = -1
            for _, blk in ipairs({ sb1, sb2 }) do
                if blk and not bitutil.is_all_zero(blk) then
                    local txn = bitutil.get_bits_le(blk, 12, 16)
                    local val = bitutil.get_bits_signed_le(blk, 28, 24)
                    if txn > latest_txn then
                        latest_txn = txn
                        latest_bal = val
                    end
                end
            end
            if latest_bal ~= nil then
                balances[#balances + 1] = {
                    label = "Purse " .. tostring(#balances + 1),
                    value = currency.format(latest_bal, curr),
                }
            end
        end
    end

    local fields = {
        { label = "Issuer ID", value = string.format("0x%03X", aid) },
        { label = "Status", value = STATUS_NAMES[status] or string.format("0x%02X", status) },
    }
    local exp_str = en1545.parse_date_2000(exp_days)
    if exp_str then
        fields[#fields + 1] = { label = "Expiry Date", value = exp_str }
    end

    return {
        title = info and info.name or "RKF Transit Card",
        subtitle = info and info.subtitle or "Nordic RKF Standard",
        card_number = format_serial(aid, hw_serial, cust_num),
        balances = balances,
        fields = fields,
    }
end

return { M }
