-- Helper wrapper over ChameLab's card dump table (MIFARE Classic & Ultralight)
local bitutil = require("core.bitutil")

local M = {}

local CLASSIC_TAGS = {
    MifareMini = 5,
    Mifare1024 = 16,
    Mifare2048 = 32,
    Mifare4096 = 40,
}

local ULTRALIGHT_TAGS = {
    Mf0Icu1 = true,
    Mf0Icu2 = true,
    Mf0Ul11 = true,
    Mf0Ul21 = true,
    Ntag210 = true,
    Ntag212 = true,
    Ntag213 = true,
    Ntag215 = true,
    Ntag216 = true,
}

function M.is_classic(card)
    return CLASSIC_TAGS[card.tag] ~= nil
end

function M.is_ultralight(card)
    return ULTRALIGHT_TAGS[card.tag] == true
end

function M.sector_count(card)
    local sc = CLASSIC_TAGS[card.tag]
    if sc then
        return sc
    end
    local bc = card.block_count or (card.blocks and #card.blocks or 0)
    if bc >= 256 then return 40 end
    if bc >= 128 then return 32 end
    if bc >= 64 then return 16 end
    if bc >= 20 then return 5 end
    return 0
end

function M.sector_block_count(sector)
    if sector >= 32 then
        return 16
    end
    return 4
end

function M.sector_data_block_count(sector)
    if sector >= 32 then
        return 15
    end
    return 3
end

function M.sector_first_block(sector)
    if sector < 32 then
        return sector * 4
    end
    return 128 + (sector - 32) * 16
end

function M.block_bytes(card, abs_block_idx)
    if not card or not card.blocks then
        return nil
    end
    local cache = card._byte_cache
    if not cache then
        cache = {}
        card._byte_cache = cache
    end
    local cached = cache[abs_block_idx]
    if cached ~= nil then
        return cached or nil
    end
    local row = card.blocks[abs_block_idx + 1]
    if not row or not row.read or not row.hex or #row.hex == 0 then
        cache[abs_block_idx] = false
        return nil
    end
    local bytes = bitutil.from_hex(row.hex)
    cache[abs_block_idx] = bytes
    return bytes
end

function M.get_block(card, sector, block_in_sector)
    if sector < 0 or sector >= M.sector_count(card) then
        return nil
    end
    if block_in_sector < 0 or block_in_sector >= M.sector_block_count(sector) then
        return nil
    end
    return M.block_bytes(card, M.sector_first_block(sector) + block_in_sector)
end

function M.get_trailer(card, sector)
    return M.get_block(card, sector, M.sector_block_count(sector) - 1)
end

function M.sector_readable(card, sector)
    local data_blocks = M.sector_data_block_count(sector)
    for b = 0, data_blocks - 1 do
        if not M.get_block(card, sector, b) then
            return false
        end
    end
    return true
end

function M.read_blocks(card, sector, start_block, count)
    local parts = {}
    for i = 0, count - 1 do
        local blk = M.get_block(card, sector, start_block + i)
        if not blk then
            return nil
        end
        parts[i + 1] = blk
    end
    return bitutil.concat(table.unpack(parts))
end

function M.get_sector_data(card, sector)
    return M.read_blocks(card, sector, 0, M.sector_data_block_count(sector))
end

function M.get_page(card, page_idx)
    return M.block_bytes(card, page_idx)
end

function M.read_pages(card, start_page, count)
    local parts = {}
    for i = 0, count - 1 do
        local p = M.get_page(card, start_page + i)
        if not p or #p < 4 then
            return nil
        end
        parts[i + 1] = p
    end
    return bitutil.concat(table.unpack(parts))
end

function M.uid_bytes(card)
    if not card or not card.uid or #card.uid == 0 then
        return nil
    end
    return bitutil.from_hex(card.uid)
end

return M
