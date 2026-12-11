return {
    inspect = function(args)
        local info = chamelab.device.info()
        info.active_slot = chamelab.device.active_slot()
        info.capabilities = chamelab.device.capabilities()
        return info
    end
}
