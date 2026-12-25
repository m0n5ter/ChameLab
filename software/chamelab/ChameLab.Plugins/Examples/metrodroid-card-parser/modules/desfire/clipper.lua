-- Bay Area Clipper (MIFARE DESFire)
-- Ported from Metrodroid ClipperTransitData.kt (revision b910c180, GPL-3.0-or-later).
local bitutil = require("core.bitutil")
local currency = require("core.currency")
local desfire = require("core.desfire")
local time = require("core.time")

local APP_ID = "9011F2"
local EPOCH_1900_DAYS = time.days_from_civil(1900, 1, 1)
local EPOCH_1900_TO_1970_SECS = 2208988800

local AGENCIES = {
    [ 0x01 ] = { name = "AC Transit", mode = "bus" },
    [ 0x04 ] = { name = "BART", mode = "metro" },
    [ 0x06 ] = { name = "Caltrain", mode = "train" },
    [ 0x08 ] = { name = "County Connection", mode = "bus" },
    [ 0x0B ] = { name = "Golden Gate Transit", mode = "bus" },
    [ 0x0F ] = { name = "SamTrans", mode = "bus" },
    [ 0x11 ] = { name = "VTA", mode = "tram" },
    [ 0x12 ] = { name = "SFMTA / Muni", mode = "bus" },
    [ 0x13 ] = { name = "Golden Gate Ferry", mode = "ferry" },
    [ 0x19 ] = { name = "SF Bay Ferry", mode = "ferry" },
    [ 0x1B ] = { name = "SMART", mode = "train" },
}

local function clipper_secs_to_str(secs_since_1900)
    if not secs_since_1900 or secs_since_1900 <= EPOCH_1900_TO_1970_SECS then
        return nil
    end
    local unix_secs = secs_since_1900 - EPOCH_1900_TO_1970_SECS
    -- Pacific Standard Time (-08:00)
    return time.secs_to_datetime(time.EPOCH_1970, unix_secs, -480)
end

local function parse_refill(rec)
    if not rec or #rec < 32 or bitutil.is_all_zero(rec) then return nil end
    local ts = bitutil.u32_be(rec, 4)
    if ts == 0 then return nil end
    local agency_id = bitutil.u16_be(rec, 8)
    local machine_id = bitutil.u32_be(rec, 10)
    local amount = bitutil.u16_be(rec, 14)
    local agency_info = AGENCIES[agency_id]
    local trip = {
        timestamp = clipper_secs_to_str(ts),
        mode = "topup",
        agency = agency_info and agency_info.name or string.format("Agency 0x%04X", agency_id),
        fare = currency.format(-amount, "USD"),
    }
    if machine_id > 0 then
        trip.route = string.format("Machine #%d", machine_id)
    end
    return trip
end

local function parse_trip(rec)
    if not rec or #rec < 32 or bitutil.is_all_zero(rec) then return nil end
    local ts = bitutil.u32_be(rec, 12)
    if ts == 0 then return nil end
    local agency_id = bitutil.u16_be(rec, 2)
    local fare = bitutil.u16_be(rec, 6)
    local from_st = bitutil.u16_be(rec, 20)
    local to_st = bitutil.u16_be(rec, 22)
    local agency_info = AGENCIES[agency_id]
    local trip = {
        timestamp = clipper_secs_to_str(ts),
        mode = agency_info and agency_info.mode or "other",
        agency = agency_info and agency_info.name or string.format("Agency 0x%04X", agency_id),
        fare = currency.format(fare, "USD"),
    }
    if from_st > 0 then trip.start_station = string.format("#%d", from_st) end
    if to_st > 0 then trip.end_station = string.format("#%d", to_st) end
    return trip
end

local clipper = {
    id = "clipper_desfire",
    can_parse = function(card)
        return desfire.has_app(card, APP_ID)
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)

        local serial = nil
        local f_id = desfire.get_file_bytes(card, APP_ID, 0x08)
        if f_id and #f_id >= 5 then
            serial = string.format("%.0f", bitutil.u32_be(f_id, 1))
        end

        local balances = {}
        local f_bal = desfire.get_file_bytes(card, APP_ID, 0x02)
        if f_bal and #f_bal >= 20 then
            local signed_cents = bitutil.to_signed(bitutil.u16_be(f_bal, 18), 16)
            balances[#balances + 1] = {
                label = "Cash Value",
                value = currency.format(signed_cents, "USD"),
            }
        else
            local st = desfire.file_status(card, APP_ID, 0x02)
            if st ~= "Ok" then
                warnings[#warnings + 1] = "Balance file (0x02) unavailable: " .. st
            end
        end

        local fields = {}
        local f_ecard = desfire.get_file_bytes(card, APP_ID, 0x01)
        if f_ecard and #f_ecard >= 10 then
            local expiry_days = bitutil.u16_be(f_ecard, 8)
            if expiry_days > 0 then
                local exp_str = time.days_to_date(EPOCH_1900_DAYS, expiry_days)
                if exp_str then
                    fields[#fields + 1] = { label = "Expiry", value = exp_str }
                end
            end
        end

        local trips = {}
        local f_refills = desfire.get_file_bytes(card, APP_ID, 0x04)
        if f_refills then
            local recs = desfire.split_fixed_records(f_refills, 32)
            for i = 1, #recs do
                local t = parse_refill(recs[i])
                if t then trips[#trips + 1] = t end
            end
        end

        local f_trips = desfire.get_file_bytes(card, APP_ID, 0x0E)
        if f_trips then
            local recs = desfire.split_fixed_records(f_trips, 32)
            for i = 1, #recs do
                local t = parse_trip(recs[i])
                if t then trips[#trips + 1] = t end
            end
        end

        table.sort(trips, function(a, b)
            return (a.timestamp or "") > (b.timestamp or "")
        end)

        return {
            title = "Clipper",
            subtitle = "San Francisco Bay Area, USA",
            card_number = serial,
            balances = balances,
            fields = fields,
            trips = trips,
            warnings = warnings,
        }
    end,
}

return { clipper }
