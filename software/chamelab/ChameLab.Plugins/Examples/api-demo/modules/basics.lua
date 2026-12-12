local H = require("helpers")
local profile = require("profile")

return {
    overview = function()
        local catalog = require("catalog")
        local lookup = {}
        for _, item in ipairs(catalog) do lookup[item.name] = item end
        local found = {}
        local function walk(value, prefix)
            for name, member in pairs(value) do
                local path = prefix == "" and name or prefix .. "." .. name
                if type(member) == "function" then

                    found[#found + 1] = path
                elseif type(member) == "table" then walk(member, path) end
            end
        end
        walk(chamelab, "")
        table.sort(found)
        local functions = {}
        for _, name in ipairs(found) do
            local item = lookup[name] or { description = "New host function." }
            local enabled = item.action ~= nil and not item.reference_only and not item.hardware
            local target = enabled and item.action or (item.hardware and "Device demo" or "Reference")
            chamelab.log("chamelab." .. name .. " -> " .. target .. ": " .. item.description)
            functions[#functions + 1] = {
                api = "chamelab." .. name, action = target,
                available_in_this_edition = enabled, description = item.description,
            }
        end
        local lua_functions = {}
        for name, value in pairs(_G) do
            if type(value) == "function" then lua_functions[#lua_functions + 1] = name end
        end
        for _, name in ipairs({"math", "string", "table", "bit32", "coroutine"}) do
            for member, value in pairs(_G[name] or {}) do
                if type(value) == "function" then lua_functions[#lua_functions + 1] = name .. "." .. member end
            end
        end
        table.sort(lua_functions)
        print("API " .. chamelab.api_version .. ": " .. #functions .. " native functions. Edition: " .. profile.edition)
        print("print is the log alias; require loads this package's modules. UI available: " .. tostring(chamelab.ui.available))
        return {
            edition = profile.edition, api_version = chamelab.api_version,
            ui_available = chamelab.ui.available, native_function_count = #functions,
            functions = functions, lua_functions = lua_functions,
            globals = { "print(...) aliases chamelab.log(...)", "require('helpers') loads modules/helpers.lua" },
        }
    end,

    inputs = function(args)
        chamelab.log("Text", args.text, "Boolean", args.enabled, "Number", args.ratio, "Integer", args.count)
        chamelab.log("Dropdown", args.dropdown, "Radio", args.radio, "Pills", args.pills)
        chamelab.log("4-byte HexBox", H.hex(args.uid))
        chamelab.log("64-byte fixed HexEditor", H.hex(args.fixed_dump))
        chamelab.log("Variable HexEditor bytes", #args.dump)
        return {
            text = args.text, enabled = args.enabled, ratio = args.ratio, count = args.count,
            dropdown = args.dropdown, radio = args.radio, pills = args.pills,
            fixed_uid = H.hex(args.uid), fixed_dump = H.hex(args.fixed_dump),
            dump_length = #args.dump, dump_hex = H.hex(args.dump),
            optional_text_present = args.optional_text ~= nil,
        }
    end,

    utilities = function(args)
        local started = chamelab.elapsed_ms()
        local bytes = chamelab.bytes.from_hex(args.hex)
        local random = chamelab.bytes.random(args.random_bytes)
        local cached = require("helpers")
        assert(rawequal(H, cached), "Package modules should be cached within an invocation.")
        chamelab.log("Decoded bytes", #bytes, "Round trip", chamelab.bytes.to_hex(bytes))
        print("print and chamelab.log use the same tool output.")
        chamelab.sleep(args.delay_ms)
        local thread = coroutine.create(function(value) coroutine.yield(value * 2); return value * 3 end)
        local resumed, yielded = coroutine.resume(thread, 7)
        assert(resumed)
        local sample = {3, 1, 2}
        table.sort(sample)
        return {
            api_version = chamelab.api_version, lua_version = _VERSION,
            random_hex = H.hex(random), round_trip = H.hex(bytes),
            elapsed_ms = chamelab.elapsed_ms() - started,
            module_cache = rawequal(H, cached),
            lua_library_examples = {
                math = math.floor(3.9), string = string.upper("lua"), table = table.concat(sample, ","),
                bit32 = bit32.bxor(0xAA, 0xFF), coroutine = yielded,
            },
        }
    end,

    storage = function(args)
        local before = chamelab.storage.get("demo.counter")
        local count = (tonumber(before) or 0) + 1
        chamelab.storage.set("demo.counter", tostring(count))
        chamelab.storage.set("demo.message", args.message)
        local saved_message = chamelab.storage.get("demo.message")
        chamelab.storage.set("demo.temporary", "Removed before this run completes")
        chamelab.storage.set("demo.temporary", nil)
        local deleted = chamelab.storage.get("demo.temporary") == nil
        if args.reset then chamelab.storage.set("demo.counter", nil) end
        chamelab.log("Successful runs commit plugin storage. Failed or cancelled runs discard it.")
        return { previous_counter = before or "unset", counter = count, message = saved_message,
            nil_deleted_key = deleted, counter_reset = args.reset }
    end,
}
