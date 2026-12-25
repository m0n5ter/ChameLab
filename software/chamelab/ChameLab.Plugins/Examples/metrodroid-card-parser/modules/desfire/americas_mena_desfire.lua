-- Americas / MENA / Generic MIFARE DESFire cards:
-- TriMet Hop Fastpass, Hafilat, Nol, HOLO, Presto, Blank/Unauthorized DESFire
-- Ported from Metrodroid (revision b910c180, GPL-3.0-or-later).
local bitutil = require("core.bitutil")
local desfire = require("core.desfire")

local trimet_hop = {
    id = "trimet_hop_desfire",
    can_parse = function(card)
        return desfire.has_app(card, "E010F2")
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)
        local serial = nil
        local f1 = desfire.get_file_bytes(card, "E010F2", 0x01)
        if f1 and #f1 >= 12 then
            serial = bitutil.read_ascii(f1, 0, #f1)
            if serial == "" then serial = nil end
        end
        return {
            title = "Hop Fastpass",
            subtitle = "Portland, OR, USA",
            card_number = serial or (card.uid and #card.uid > 0 and card.uid or nil),
            fields = { { label = "Note", value = "Account-based card; only card identifier is stored on the card." } },
            warnings = warnings,
        }
    end,
}

local hafilat = {
    id = "hafilat_desfire",
    can_parse = function(card)
        return desfire.has_app(card, "107F20")
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)
        return {
            title = "Hafilat",
            subtitle = "Abu Dhabi, UAE",
            card_number = card.uid and #card.uid > 0 and card.uid or nil,
            warnings = warnings,
        }
    end,
}

local nol = {
    id = "nol_desfire",
    can_parse = function(card)
        return desfire.has_app(card, "004078")
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)
        return {
            title = "Nol",
            subtitle = "Dubai, UAE",
            card_number = card.uid and #card.uid > 0 and card.uid or nil,
            fields = { { label = "Note", value = "Only card identification is readable without operator keys." } },
            warnings = warnings,
        }
    end,
}

local holo = {
    id = "holo_desfire",
    can_parse = function(card)
        return desfire.has_app(card, "010400")
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)
        return {
            title = "HOLO",
            subtitle = "Oahu, HI, USA",
            card_number = card.uid and #card.uid > 0 and card.uid or nil,
            fields = { { label = "Note", value = "Account-based card; only card identifier is readable." } },
            warnings = warnings,
        }
    end,
}

local presto = {
    id = "presto_desfire",
    can_parse = function(card)
        return desfire.has_app(card, "002000")
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)
        return {
            title = "PRESTO",
            subtitle = "Ontario, Canada",
            card_number = card.uid and #card.uid > 0 and card.uid or nil,
            warnings = warnings,
        }
    end,
}

local blank_desfire = {
    id = "blank_desfire",
    can_parse = function(card)
        if not desfire.is_desfire(card) then return false end
        local d = card.desfire
        if d.directory_status == "Empty" then return true end
        if d.directory_status == "Ok" and d.applications and #d.applications == 0 then return true end
        return false
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)
        local fields = {}
        if card.desfire.version and card.desfire.version.variant then
            fields[#fields + 1] = { label = "Chip", value = card.desfire.version.variant }
        end
        return {
            title = "Blank MIFARE DESFire",
            subtitle = "No applications present",
            card_number = card.uid and #card.uid > 0 and card.uid or nil,
            fields = fields,
            warnings = warnings,
        }
    end,
}

local unauthorized_desfire = {
    id = "unauthorized_desfire",
    can_parse = function(card)
        if not desfire.is_desfire(card) then return false end
        local d = card.desfire
        if d.directory_status == "Unauthorized" then return true end
        if not d.applications or #d.applications == 0 then return false end
        local saw_unauth = false
        for i = 1, #d.applications do
            local app = d.applications[i]
            if app.file_list_status == "Unauthorized" then
                saw_unauth = true
            elseif app.files then
                for j = 1, #app.files do
                    local f = app.files[j]
                    if f.status == "Ok" then return false end
                    if f.status == "Unauthorized" then saw_unauth = true end
                end
            end
        end
        return saw_unauth
    end,
    parse = function(card)
        local warnings = {}
        desfire.add_partial_warning(warnings, card)
        local aids = {}
        if card.desfire.applications then
            for i = 1, #card.desfire.applications do
                aids[#aids + 1] = card.desfire.applications[i].aid
            end
        end
        local fields = {}
        if #aids > 0 then
            fields[#fields + 1] = { label = "Applications", value = table.concat(aids, ", ") }
        end
        return {
            title = "Locked MIFARE DESFire",
            subtitle = "Authentication required",
            card_number = card.uid and #card.uid > 0 and card.uid or nil,
            fields = fields,
            warnings = warnings,
        }
    end,
}

return { trimet_hop, hafilat, nol, holo, presto, blank_desfire, unauthorized_desfire }
