return {
    choose = function()
        local choices = {}
        for _, language in ipairs(chamelab.settings.languages()) do
            choices[#choices + 1] = {
                id = language.code == "" and "system" or language.code,
                label = language.name
            }
        end
        local selected = chamelab.ui.choose("App language", "Choose the app's language.", choices)
        if selected == nil then return { cancelled = true } end
        local code = selected == "system" and "" or selected
        chamelab.settings.set("language", code)
        return { language = code }
    end
}
