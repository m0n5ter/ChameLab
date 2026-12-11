return {
    inspect = function(args)
        return { uid = chamelab.bytes.to_hex(args.uid), dump = chamelab.bytes.to_hex(args.dump), bytes = #args.dump }
    end
}
