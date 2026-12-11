local greeting = require("greeting")

return {
    hello = function(args)
        local runs = tonumber(chamelab.storage.get("runs") or "0") + 1
        chamelab.storage.set("runs", tostring(runs))
        local message = greeting(args.name)
        chamelab.log(message)
        local bytes = chamelab.bytes.from_hex("00FF80")
        return { message = message, runs = runs, bytes = chamelab.bytes.to_hex(bytes) }
    end
}
