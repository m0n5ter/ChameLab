-- Seattle ORCA (MIFARE DESFire)
-- Ported from Metrodroid OrcaTransitData.kt (revision b910c180, GPL-3.0-or-later).
local bitutil = require("core.bitutil")
local currency = require("core.currency")
local desfire = require("core.desfire")
local time = require("core.time")

local APP_ID = "3010F2"
local SERIAL_APP_ID = "FFFFFF"

local AGENCIES = {
    [ 0x01 ] = { name = "Community Transit", mode = "bus" },
    [ 0x02 ] = { name = "Everett Transit", mode = "bus" },
    [ 0x03 ] = { name = "King County Metro", mode = "bus" },
    [ 0x04 ] = { name = "Kitsap Transit", mode = "bus" },
    [ 0x05 ] = { name = "Pierce Transit", mode = "bus" },
    [ 0x06 ] = { name = "Sound Transit", mode = "train" },
    [ 0x07 ] = { name = "Washington State Ferries", mode = "ferry" },
    [ 0x08 ] = { name = "Seattle Streetcar", mode = "tram" },
}

local function parse_record(rec, is_topup_file)
    if not rec or #rec < 48 or bitutil.is_all_zero(rec) then
        return nil
    end
    local agency_id = bitutil.get_bits_be(rec, 24, 4)
    local ts = bitutil.get_bits_be(rec, 28, 32)
    if ts == 0 then
        return nil
    end
    local coach_or_station = bitutil.get_bits_be(rec, 68, 24)
    local fare_cents = bitutil.get_bits_be(rec, 120, 15)
    local trans_type = bitutil.get_bits_be(rec, 136, 8)

    local agency_info = AGENCIES[agency_id]
    local mode = agency_info and agency_info.mode or "other"
    if is_topup_file or trans_type == 0x0C then
        mode = "topup"
    end

    -- Seattle Pacific Standard Time (-08:00)
    local ts_str = time.secs_to_datetime(time.EPOCH_1970, ts, -480)
    local trip = {
        timestamp = ts_str,
        mode = mode,
        agency = agency_info and agency_info.name or string.format("Agency 0x%02X", agency_id),
    }
    if fare_cents > 0 then
        local signed_fare = (mode == "topup" or trans_type == 0x03) and -fare_cents or fare_cents
        trip.fare = currency.format(signed_fare, "USD")
    end
    if coach_or_station > 0 then
        if agency_id == 0x06 or agency_id == 0x07 then
            trip.start_station = string.format("#%d", coach_or_station)
        else
            trip.route = string.format("Vehicle #%d", coach_or_station)
        end
    end
    return trip
end

local function collect_records(card, file_id)
    local recs = desfire.get_file_records(card, APP_ID, file_id)
    if recs then return recs end
    local raw = desfire.get_file_bytes(card, APP_ID, file_id)
    if raw and #raw >= 48 then
        return desfire.split_fixed_records(raw, 48)
    end
    return {}
end

local orca = {
    id = "orca_desfire",
    can_parse = function(card)
        return desfire.has_app(card, APP_ID)
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)

        local serial = nil
        local f_serial = desfire.get_file_bytes(card, SERIAL_APP_ID, 0x0F)
        if f_serial and #f_serial >= 8 then
            serial = string.format("%.0f", bitutil.u32_be(f_serial, 4))
        end

        local balances = {}
        local f_bal = desfire.get_file_bytes(card, APP_ID, 0x04)
        if f_bal and #f_bal >= 43 then
            local cents = bitutil.u16_be(f_bal, 41)
            balances[#balances + 1] = {
                label = "E-Purse",
                value = currency.format(cents, "USD"),
            }
        else
            local st = desfire.file_status(card, APP_ID, 0x04)
            if st ~= "Ok" then
                warnings[#warnings + 1] = "Balance file (0x04) unavailable: " .. st
            end
        end

        local trips = {}
        local trip_recs = collect_records(card, 0x02)
        for i = 1, #trip_recs do
            local t = parse_record(trip_recs[i], false)
            if t then trips[#trips + 1] = t end
        end

        local topup_recs = collect_records(card, 0x03)
        for i = 1, #topup_recs do
            local t = parse_record(topup_recs[i], true)
            if t then trips[#trips + 1] = t end
        end

        table.sort(trips, function(a, b)
            return (a.timestamp or "") > (b.timestamp or "")
        end)

        local fields = {}
        if card.desfire and card.desfire.version and card.desfire.version.variant then
            fields[#fields + 1] = { label = "Chip", value = card.desfire.version.variant }
        end

        return {
            title = "ORCA",
            subtitle = "Seattle, WA, USA",
            card_number = serial,
            balances = balances,
            fields = fields,
            trips = trips,
            warnings = warnings,
        }
    end,
}

return { orca }
