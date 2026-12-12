local actions = {}

local function include(module)
    for name, action in pairs(require(module)) do actions[name] = action end
end

include("basics")
include("dialogs")
include("data")
include("lab")

return actions
