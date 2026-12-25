-- Metrodroid card parser for ChameLab (MIFARE Classic, Ultralight & DESFire)
-- Ported from Metrodroid (revision b910c180, GPL-3.0-or-later).
local cardlib = require("core.card")
local desfire = require("core.desfire")

local CLASSIC_MODULES = {
    "classic.oyster",
    "classic.ovc",
    "classic.erg_cards",
    "classic.nextfare_cards",
    "classic.oceania",
    "classic.americas",
    "classic.europe_west",
    "classic.europe_east",
    "classic.rkf",
    "classic.asia_africa",
}

local ULTRALIGHT_MODULES = {
    "ultralight.nextfare_ul_cards",
    "ultralight.americas_ul",
    "ultralight.europe_ul",
    "ultralight.asia_ul",
}

local DESFIRE_MODULES = {
    "desfire.orca",
    "desfire.clipper",
    "desfire.oceania_desfire",
    "desfire.europe_desfire",
    "desfire.americas_mena_desfire",
}

local matched_parser = nil

local function find_parser(card)
    if not card then
        return nil
    end
    local modules = nil
    if desfire.is_desfire(card) then
        modules = DESFIRE_MODULES
    elseif card.blocks and cardlib.is_classic(card) then
        modules = CLASSIC_MODULES
    elseif card.blocks and cardlib.is_ultralight(card) then
        modules = ULTRALIGHT_MODULES
    else
        return nil
    end

    for i = 1, #modules do
        local list = require(modules[i])
        for j = 1, #list do
            local parser = list[j]
            local ok, matched = pcall(parser.can_parse, card)
            if ok and matched then
                return parser
            end
        end
    end
    return nil
end

return {
    can_parse = function(card)
        matched_parser = find_parser(card)
        return matched_parser ~= nil
    end,
    parse = function(card)
        local parser = matched_parser or find_parser(card)
        if not parser then
            return nil
        end
        return parser.parse(card)
    end,
}
