return {
    ["nonce-lab"] = function(args)
        local samples = args.scenario == "fresh"
            and { "Amber", "Blue", "Coral", "Green", "Violet", "White" }
            or { "Amber", "Blue", "Amber", "Coral", "Blue", "Amber" }
        return chamelab.ui.progress("Simulated nonce collection", "Replaying a fictional trace...", function(report)
            local seen, unique, repeats = {}, 0, 0
            local trace = {}
            for i, sample in ipairs(samples) do
                local repeated = seen[sample] == true
                seen[sample] = true
                if repeated then repeats = repeats + 1 else unique = unique + 1 end
                trace[i] = { sample = sample, repeated = repeated }
                report({ current = i, total = #samples,
                    message = i .. " samples, " .. unique .. " distinct, " .. repeats .. " repeated" })
                chamelab.log("Sample", i, sample, repeated and "repeated" or "new")
                chamelab.sleep(350)
            end
            return { simulated = true, samples = #samples, distinct = unique, repeated = repeats, trace = trace }
        end)
    end,

    ["replay-lab"] = function()
        local answer = chamelab.ui.choose("Replay simulation", "A verifier already accepted one response. Predict what happens when the response is presented again.",
            { { id = "accept", label = "Accept" }, { id = "reject", label = "Reject" } }, { presentation = "pills" })
        if answer == nil then return { cancelled = true } end
        -- These are verdicts from a fictional trace, not a protocol or credential implementation.
        local cases = {
            { event = "Original response", without_freshness_check = "accept", with_freshness_check = "accept" },
            { event = "Repeated response", without_freshness_check = "accept", with_freshness_check = "reject" },
            { event = "Fresh response", without_freshness_check = "accept", with_freshness_check = "accept" },
        }
        chamelab.ui.message("Replay verdict", "The verifier that tracks freshness rejected the repeated response. The verifier without that check accepted it.")
        return { simulated = true, prediction = answer, matched_freshness_check = answer == "reject", cases = cases }
    end,
}
