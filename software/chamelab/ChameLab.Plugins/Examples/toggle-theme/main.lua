return {
    toggle = function()
        local current = chamelab.settings.get("theme")
        local theme = current == "Dark" and "Light" or "Dark"
        chamelab.settings.set("theme", theme)
        return { theme = theme }
    end
}
