-- Common DESFire snapshot access helpers for Metrodroid card parsers
local bitutil = require("core.bitutil")

local M = {}

function M.is_desfire(card)
    return card ~= nil and card.desfire ~= nil
end

function M.normalize_aid(aid)
    if type(aid) == "number" then
        return string.format("%06X", aid)
    end
    if type(aid) == "string" then
        return string.upper(aid)
    end
    return ""
end

function M.get_app(card, aid)
    if not M.is_desfire(card) then return nil end
    local apps = card.desfire.applications
    if not apps then return nil end
    local target = M.normalize_aid(aid)
    for i = 1, #apps do
        local app = apps[i]
        if app and app.aid and string.upper(app.aid) == target then
            return app
        end
    end
    return nil
end

function M.has_app(card, aid)
    return M.get_app(card, aid) ~= nil
end

function M.has_any_app(card, aids)
    for i = 1, #aids do
        if M.has_app(card, aids[i]) then
            return true
        end
    end
    return false
end

function M.get_file(card, aid, file_id)
    local app = M.get_app(card, aid)
    if not app or not app.files then return nil end
    for i = 1, #app.files do
        local f = app.files[i]
        if f and f.id == file_id then
            return f
        end
    end
    return nil
end

function M.file_status(card, aid, file_id)
    local f = M.get_file(card, aid, file_id)
    if not f then return "Missing" end
    return f.status or "Error"
end

function M.get_file_bytes(card, aid, file_id)
    local f = M.get_file(card, aid, file_id)
    if not f or f.status ~= "Ok" or not f.data or #f.data == 0 then
        return nil
    end
    return bitutil.from_hex(f.data)
end

function M.get_file_records(card, aid, file_id)
    local f = M.get_file(card, aid, file_id)
    if not f or f.status ~= "Ok" then
        return nil
    end
    if f.records and #f.records > 0 then
        local out = {}
        for i = 1, #f.records do
            out[i] = bitutil.from_hex(f.records[i])
        end
        return out
    end
    return nil
end

function M.get_file_value(card, aid, file_id)
    local f = M.get_file(card, aid, file_id)
    if not f or f.status ~= "Ok" then
        return nil
    end
    return f.value
end

function M.split_fixed_records(bytes, rec_size)
    if not bytes or not rec_size or rec_size <= 0 then
        return {}
    end
    local out = {}
    local count = math.floor(#bytes / rec_size)
    for i = 0, count - 1 do
        out[#out + 1] = bitutil.slice(bytes, i * rec_size, rec_size)
    end
    return out
end

function M.add_partial_warning(warnings, card)
    if card and card.desfire and card.desfire.partial then
        warnings[#warnings + 1] = "Partial DESFire snapshot: card was removed before reading finished."
    end
end

function M.luhn_check_digit(digits_str)
    local sum = 0
    local double = true
    for i = #digits_str, 1, -1 do
        local d = tonumber(string.sub(digits_str, i, i)) or 0
        if double then
            d = d * 2
            if d > 9 then d = d - 9 end
        end
        sum = sum + d
        double = not double
    end
    return (10 - (sum % 10)) % 10
end

return M
