local H = {}

function H.interactive()
    assert(chamelab.ui.available, "This action needs ChameLab's shared dialogs.")
end

function H.cancelled()
    return { cancelled = true }
end

function H.hex(bytes)
    return chamelab.bytes.to_hex(bytes)
end

function H.name_list(rows, limit)
    local names = {}
    for i = 1, math.min(#rows, limit or 10) do names[#names + 1] = rows[i].name end
    return names
end

return H
