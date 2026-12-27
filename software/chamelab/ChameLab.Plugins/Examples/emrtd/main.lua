local ui = chamelab.ui
local title = "eMRTD reader"

local function read(access)
    local document = ui.progress(title, "Reading eMRTD data and portrait...", function()
        return chamelab.device.read_emrtd(access)
    end)
    local message = table.concat({
        document.surname .. ", " .. document.given_names,
        "Document number: " .. document.number,
        "Issuer: " .. document.issuer,
        "Nationality: " .. document.nationality,
        "Date of birth (YYMMDD): " .. document.birth,
        "Expiration (YYMMDD): " .. document.expiry,
        "Sex: " .. document.sex,
        "Access: " .. document.authentication,
        "EF.SOD hashes: " .. document.hashes
    }, "\n")
    if document.portrait then
        ui.image(title, message, document.portrait)
    else
        ui.message(title, message .. "\nNo portrait available.")
    end
    return {authentication = document.authentication, hashes = document.hashes, portrait = document.portrait ~= nil}
end

return {read = read, mrz = read, can = read}
