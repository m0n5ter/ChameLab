-- Metrodroid card parser for ChameLab (MIFARE Classic & Ultralight)
-- Ported from Metrodroid (GPL-3.0-or-later).
local cardlib = require("core.card")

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

local matched_parser = nil

local function find_parser(card)
    if not card or not card.blocks then
        return nil
    end
    local modules = nil
    if cardlib.is_classic(card) then
        modules = CLASSIC_MODULES
    elseif cardlib.is_ultralight(card) then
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
