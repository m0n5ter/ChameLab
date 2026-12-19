-- Cubic Nextfare MIFARE Classic deployments:
-- 1. Go card (Brisbane / South East Queensland, Australia)
-- 2. TAP (Los Angeles, USA)
-- 3. Go-To card (Minneapolis / St. Paul, USA)
-- 4. Generic Cubic Nextfare fallback
local bitutil = require("core.bitutil")
local cardlib = require("core.card")
local nextfare = require("core.nextfare")

local SEQ_SYS1 = "5A5B20212223"
local SEQ_SYS2 = "202122230101"
local US_BLOCK1 = "16181A1B1C1D1E1F010101010101"
local MSP_BLOCK2 = "3F332211C0CCDDEE3F33221101FE01FE"

local SEQ_TICKETS = {
    [ 0x0801 ] = "Adult",
    [ 0x0802 ] = "Child",
    [ 0x0803 ] = "Concession",
    [ 0x0804 ] = "Senior",
    [ 0x0806 ] = "Pensioner",
    [ 0x0C01 ] = "Adult (Paper)",
    [ 0x0C02 ] = "Child (Paper)",
}

local seq_go = {
    id = "seq_go",
    can_parse = function(card)
        if not nextfare.has_manufacturer_magic(card) then
            return false
        end
        local sc = nextfare.get_system_code(card)
        return sc ~= nil and (bitutil.equals_hex(sc, SEQ_SYS1) or bitutil.equals_hex(sc, SEQ_SYS2))
    end,
    parse = function(card)
        return nextfare.parse(card, {
            title = "Go card",
            subtitle = "Brisbane / South East Queensland, Australia",
            currency = "AUD",
            merge_journeys = true,
            ticket_class = function(t) return SEQ_TICKETS[t] or string.format("0x%04X", t) end,
            map_mode = function(m)
                if m == 0x05 then return "bus" end
                if m == 0x0B then return "ferry" end
                if m == 0x0C or m == 0x0E then return "train" end
                if m == 0x12 then return "tram" end
                return "other"
            end,
        })
    end,
}

local lax_tap = {
    id = "lax_tap",
    can_parse = function(card)
        local b1 = cardlib.get_block(card, 0, 1)
        local b2 = cardlib.get_block(card, 0, 2)
        if not b1 or not b2 then
            return false
        end
        return bitutil.equals_hex(bitutil.slice(b1, 1, 14), US_BLOCK1) and bitutil.is_all_zero(b2, 0, 4)
    end,
    parse = function(card)
        return nextfare.parse(card, {
            title = "TAP",
            subtitle = "Los Angeles, USA (Transit Access Pass)",
            currency = "USD",
            merge_journeys = false,
            map_mode = function(m)
                if m == 0x01 or m == 0x03 then return "bus" end
                if m == 0x02 or m == 0x04 then return "metro" end
                return "other"
            end,
        })
    end,
}

local msp_goto = {
    id = "msp_goto",
    can_parse = function(card)
        local b1 = cardlib.get_block(card, 0, 1)
        local b2 = cardlib.get_block(card, 0, 2)
        if not b1 or not b2 then
            return false
        end
        return bitutil.equals_hex(bitutil.slice(b1, 1, 14), US_BLOCK1) and bitutil.equals_hex(b2, MSP_BLOCK2)
    end,
    parse = function(card)
        return nextfare.parse(card, {
            title = "Go-To card",
            subtitle = "Minneapolis / St. Paul, USA (Metro Transit)",
            currency = "USD",
            merge_journeys = false,
        })
    end,
}

local nextfare_generic = {
    id = "nextfare_generic",
    can_parse = function(card)
        return nextfare.has_manufacturer_magic(card)
    end,
    parse = function(card)
        return nextfare.parse(card, {
            title = "Nextfare",
            subtitle = "Cubic Nextfare Transit Card",
            currency = "XXX",
            merge_journeys = true,
        })
    end,
}

return { seq_go, lax_tap, msp_goto, nextfare_generic }
