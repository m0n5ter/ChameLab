return function()
    if type(chamelab.device.scan_hf) ~= "function" then
        return { available = false, message = "This action requires a ChameLab build with device.scan_hf." }
    end
    if chamelab.ui.available and not chamelab.ui.confirm("Scan an ISO 14443-A card",
        "Place a card by the Chameleon's HF antenna, then press OK.") then return { cancelled = true } end

    local cards = chamelab.device.scan_hf()
    if #cards == 0 then
        chamelab.log("No ISO 14443-A card found. Move the card closer to the HF antenna and run again.")
    end
    for i, card in ipairs(cards) do
        chamelab.log(i, "UID " .. card.uid, "ATQA " .. card.atqa, "SAK " .. card.sak,
            "ATS " .. (card.ats ~= "" and card.ats or "-"))
    end
    return { count = #cards, cards = cards }
end
