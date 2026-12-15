local H = require("helpers")

return function(args)
    H.interactive()
    if type(chamelab.mifare.read_1k) ~= "function" then
        return { available = false, message = "Update ChameLab to a build with mifare.read_1k()." }
    end
    local keys = {}
    for sector = 0, 15 do
        local bytes = args.key
        if args.key_mode == "per-sector" then
            bytes = {}
            for offset = 1, 6 do bytes[offset] = args.sector_keys[sector * 6 + offset] end
        end
        keys[sector + 1] = { sector = sector, key_type = args.key_type, key = H.hex(bytes) }
    end
    if not chamelab.ui.confirm("Read MIFARE Classic 1K",
        "Place your card on the HF antenna and keep it there while reading all 64 blocks with the supplied keys.") then
        return H.cancelled()
    end
    local result = chamelab.ui.progress("Read MIFARE Classic 1K", "Reading 64 blocks...", function(report)
        return chamelab.mifare.read_1k(keys)
    end)
    for _, row in ipairs(result.blocks) do
        chamelab.log(string.format("%02d", row.block), row.read and row.hex or row.error)
    end
    chamelab.log("Read", result.blocks_read, "of 64 blocks. Complete", result.complete)
    chamelab.log(result.note)
    return result
end
