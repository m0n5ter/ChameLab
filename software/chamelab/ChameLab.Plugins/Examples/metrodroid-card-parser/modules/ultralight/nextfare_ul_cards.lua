-- Cubic Nextfare MIFARE Ultralight deployments:
-- 1. Compass (Vancouver, Canada)
-- 2. Ventra (Chicago, USA)
-- 3. Generic Nextfare Ultralight
local bitutil = require("core.bitutil")
local cardlib = require("core.card")
local nextfare_ul = require("core.nextfare_ul")

local COMPASS_PRODUCTS = {
    [ 0x01 ] = "DayPass",
    [ 0x02 ] = "1-Zone Ticket",
    [ 0x03 ] = "2-Zone Ticket",
    [ 0x04 ] = "3-Zone Ticket",
    [ 0x0F ] = "4-Zone West Coast Express One-Way",
    [ 0x11 ] = "Free Sea Island Ticket",
    [ 0x16 ] = "Exit Ticket",
    [ 0x1E ] = "1-Zone with YVR AddFare",
    [ 0x1F ] = "2-Zone with YVR AddFare",
    [ 0x20 ] = "3-Zone with YVR AddFare",
    [ 0x21 ] = "DayPass with YVR AddFare",
    [ 0x22 ] = "Bulk DayPass",
    [ 0x23 ] = "Bulk 1-Zone",
    [ 0x24 ] = "Bulk 2-Zone",
    [ 0x25 ] = "Bulk 3-Zone",
    [ 0x29 ] = "GradPass",
}

local function check_head(card)
    local p4 = cardlib.get_page(card, 4)
    if not p4 then return false end
    local head = bitutil.u24_be(p4, 0)
    return head == 0x0A0400 or head == 0x0A0800
end

local compass_ul = {
    id = "compass_ul",
    can_parse = function(card)
        if not check_head(card) then return false end
        local p5 = cardlib.get_page(card, 5)
        local p6 = cardlib.get_page(card, 6)
        if not p5 or not p6 then return false end
        return p5[2] == 1 and bit32.band(p5[3], 0x80) == 0x80 and p5[4] == 0 and bitutil.u24_be(p6, 0) == 0
    end,
    parse = function(card)
        return nextfare_ul.parse(card, {
            title = "Compass",
            subtitle = "Vancouver, Canada (TransLink)",
            currency = "CAD",
            product_names = COMPASS_PRODUCTS,
            is_bus = function(route) return route == 5 end,
        })
    end,
}

local ventra_ul = {
    id = "ventra_ul",
    can_parse = function(card)
        if not check_head(card) then return false end
        local p5 = cardlib.get_page(card, 5)
        local p6 = cardlib.get_page(card, 6)
        if not p5 or not p6 then return false end
        return p5[2] == 1 and bit32.band(p5[3], 0x80) == 0 and p5[4] == 0 and bitutil.u24_be(p6, 0) == 0
    end,
    parse = function(card)
        return nextfare_ul.parse(card, {
            title = "Ventra",
            subtitle = "Chicago, USA (CTA)",
            currency = "USD",
            is_bus = function(route) return route == 0x03 or route == 0x04 end,
        })
    end,
}

local nextfare_ul_generic = {
    id = "nextfare_ul_generic",
    can_parse = function(card)
        return check_head(card)
    end,
    parse = function(card)
        return nextfare_ul.parse(card, {
            title = "Nextfare Ultralight",
            subtitle = "Cubic Nextfare Ultralight Ticket",
            currency = "XXX",
        })
    end,
}

return { compass_ul, ventra_ul, nextfare_ul_generic }
