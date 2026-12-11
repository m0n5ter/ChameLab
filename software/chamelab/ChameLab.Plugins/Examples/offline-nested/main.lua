return {
    recover = function()
        local keys = chamelab.recovery.nested({
            uid = 2374329723, distance = 613,
            nt0 = 1999585272, nt0_enc = 3173333529, par0 = 3,
            nt1 = 128306861, nt1_enc = 2363514210, par1 = 7
        })
        chamelab.log("Candidate keys: " .. #keys .. ". Validate candidates against the card before using them.")
        return { candidates = keys }
    end
}
