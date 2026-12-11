return {
    count = function()
        local cards = chamelab.library.cards()
        chamelab.log("Saved cards: " .. #cards)
        return { count = #cards }
    end
}
