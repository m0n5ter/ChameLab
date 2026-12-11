return {
    create = function(args)
        assert(#args.keys > 0 and #args.keys % 6 == 0, "Enter complete six-byte keys.")
        local keys = {}
        for offset = 1, #args.keys, 6 do
            local key = {}
            for index = 0, 5 do key[index + 1] = args.keys[offset + index] end
            keys[#keys + 1] = chamelab.bytes.to_hex(key)
        end
        local id = chamelab.dictionaries.save({ name = args.name, keys = keys })
        return { id = id, supplied_keys = #keys }
    end
}
