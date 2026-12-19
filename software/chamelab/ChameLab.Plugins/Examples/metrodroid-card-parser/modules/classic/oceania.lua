-- Oceania MIFARE Classic cards:
-- 1. SmartRider (Perth / Western Australia)
-- 2. MyWay (Canberra / ACT, Australia)
local bitutil = require("core.bitutil")
local cardlib = require("core.card")
local currency = require("core.currency")
local hash = require("core.hash")
local time = require("core.time")

local MYWAY_HASHES = {
    "29a61b3a4d5c818415350804c82cd834",
}

local SMARTRIDER_HASHES = {
    "e0913518a5008c03e1b3f2bb3a43ff78",
    "bc510c0183d2c0316533436038679620",
}

local SMARTRIDER_FARES = {
    [ 0x01 ] = "Standard",
    [ 0x02 ] = "Student",
    [ 0x04 ] = "Tertiary",
    [ 0x06 ] = "Senior",
    [ 0x07 ] = "Concession",
    [ 0x0E ] = "Staff",
    [ 0x0F ] = "Pensioner",
    [ 0x10 ] = "Convention",
}

local function detect_type(card)
    local trailer = cardlib.get_trailer(card, 7)
    if not trailer then return nil end
    if hash.check_sector_key_hash(trailer, "myway", MYWAY_HASHES) then
        return "myway"
    end
    if hash.check_sector_key_hash(trailer, "smartrider", SMARTRIDER_HASHES) then
        return "smartrider"
    end
    return nil
end

local function parse_balance_sector(card, sec)
    local data = cardlib.get_sector_data(card, sec)
    if not data or #data < 46 then return nil end
    local bf = data[3]
    local txn_no = bitutil.u16_le(data, 3)
    local bal = bitutil.u16_le(data, 39)
    if bit32.band(bf, 0x04) ~= 0 then
        bal = -bal
    end
    return {
        txn_no = txn_no,
        balance = bal,
    }
end

local smartrider = {
    id = "smartrider",
    can_parse = function(card)
        return detect_type(card) ~= nil
    end,
    parse = function(card)
        local kind = detect_type(card)
        if not kind then return nil end
        local is_sr = (kind == "smartrider")

        local s0b1 = cardlib.get_block(card, 0, 1)
        local serial = nil
        if s0b1 then
            serial = bitutil.to_hex(bitutil.slice(s0b1, 6, 5))
            if string.sub(serial, 1, 1) == "0" then
                serial = string.sub(serial, 2)
            end
        end

        local cfg = cardlib.get_sector_data(card, 1)
        local issue_days = cfg and bitutil.u16_le(cfg, 16) or 0
        local exp_days = cfg and bitutil.u16_le(cfg, 18) or 0
        local autoload_thresh = cfg and bitutil.u16_le(cfg, 20) or 0
        local autoload_val = cfg and bitutil.u16_le(cfg, 22) or 0
        local token_type = cfg and cfg[25] or 0

        local bal_a = parse_balance_sector(card, 2)
        local bal_b = parse_balance_sector(card, 3)
        local active = bal_a
        if bal_b and (not bal_a or bal_b.txn_no > bal_a.txn_no) then
            active = bal_b
        end
        local bal = active and active.balance or 0

        local trips = {}
        local epoch_base = is_sr and time.EPOCH_2000 or time.EPOCH_2000
        for sec = 10, 13 do
            for blk = 0, 2 do
                local b = cardlib.get_block(card, sec, blk)
                if b and #b >= 16 then
                    local ts_sec = bitutil.u32_le(b, 3)
                    if ts_sec > 0 then
                        local bf = b[8]
                        local route = bitutil.read_ascii(b, 8, 4)
                        local cost = bitutil.u16_le(b, 13)
                        local is_tap_on = bit32.band(bf, 0x10) ~= 0
                        trips[#trips + 1] = {
                            timestamp = time.secs_to_datetime(epoch_base, ts_sec, 0),
                            sort_key = ts_sec,
                            mode = "bus",
                            agency = is_sr and "Transperth" or "Transport Canberra",
                            line = #route > 0 and route or nil,
                            fare = cost > 0 and currency.format(cost, "AUD") or nil,
                            note = is_tap_on and "Tag on" or "Tag off",
                        }
                    end
                end
            end
        end
        table.sort(trips, function(a, b) return (a.sort_key or 0) > (b.sort_key or 0) end)
        for i = 1, #trips do trips[i].sort_key = nil end

        local fields = {}
        if is_sr and SMARTRIDER_FARES[token_type] then
            fields[#fields + 1] = { label = "Fare Type", value = SMARTRIDER_FARES[token_type] }
        elseif token_type > 0 then
            fields[#fields + 1] = { label = "Ticket Type", value = tostring(token_type) }
        end
        if issue_days > 0 then
            local d = time.days_to_date(time.EPOCH_1997, issue_days)
            if d then fields[#fields + 1] = { label = "Issue Date", value = d } end
        end
        if exp_days > 0 then
            local d = time.days_to_date(time.EPOCH_1997, exp_days)
            if d then fields[#fields + 1] = { label = "Expiry Date", value = d } end
        end
        if is_sr and autoload_val > 0 then
            fields[#fields + 1] = { label = "Autoload Threshold", value = currency.format(autoload_thresh, "AUD") }
            fields[#fields + 1] = { label = "Autoload Value", value = currency.format(autoload_val, "AUD") }
        end

        return {
            title = is_sr and "SmartRider" or "MyWay",
            subtitle = is_sr and "Perth, Western Australia" or "Canberra, ACT, Australia",
            card_number = serial,
            balances = {
                { label = "Balance", value = currency.format(bal, "AUD") },
            },
            fields = fields,
            trips = trips,
        }
    end,
}

return { smartrider }
