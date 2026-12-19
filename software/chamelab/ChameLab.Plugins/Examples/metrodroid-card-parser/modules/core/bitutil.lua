-- Core bit, byte, integer, BCD, hex, and formatting utilities (Lua 5.2 + bit32)
local M = {}

local band = bit32.band
local bor = bit32.bor
local bxor = bit32.bxor
local lshift = bit32.lshift
local rshift = bit32.rshift

function M.from_hex(hex)
    return chamelab.bytes.from_hex(hex)
end

function M.to_hex(bytes)
    return chamelab.bytes.to_hex(bytes)
end

function M.to_hex_lower(bytes)
    return string.lower(chamelab.bytes.to_hex(bytes))
end

function M.slice(bytes, off0, len)
    if not bytes or off0 < 0 or len < 0 or off0 + len > #bytes then
        return nil
    end
    local out = {}
    for i = 1, len do
        out[i] = bytes[off0 + i]
    end
    return out
end

function M.concat(...)
    local out = {}
    local n = 0
    local count = select("#", ...)
    for i = 1, count do
        local arr = select(i, ...)
        if arr then
            for j = 1, #arr do
                n = n + 1
                out[n] = arr[j]
            end
        end
    end
    return out
end

function M.reverse(bytes)
    local len = #bytes
    local out = {}
    for i = 1, len do
        out[i] = bytes[len - i + 1]
    end
    return out
end

function M.equals(a, b)
    if not a or not b or #a ~= #b then
        return false
    end
    for i = 1, #a do
        if a[i] ~= b[i] then
            return false
        end
    end
    return true
end

function M.equals_hex(bytes, hex)
    if not bytes then
        return false
    end
    return M.equals(bytes, M.from_hex(hex))
end

function M.starts_with(bytes, prefix)
    if not bytes or not prefix or #bytes < #prefix then
        return false
    end
    for i = 1, #prefix do
        if bytes[i] ~= prefix[i] then
            return false
        end
    end
    return true
end

function M.starts_with_hex(bytes, hex)
    return M.starts_with(bytes, M.from_hex(hex))
end

function M.is_all_zero(bytes, off0, len)
    if not bytes then
        return true
    end
    off0 = off0 or 0
    len = len or (#bytes - off0)
    if off0 < 0 or len < 0 or off0 + len > #bytes then
        return false
    end
    for i = off0 + 1, off0 + len do
        if bytes[i] ~= 0 then
            return false
        end
    end
    return true
end

function M.is_all_ff(bytes, off0, len)
    if not bytes then
        return false
    end
    off0 = off0 or 0
    len = len or (#bytes - off0)
    if off0 < 0 or len <= 0 or off0 + len > #bytes then
        return false
    end
    for i = off0 + 1, off0 + len do
        if bytes[i] ~= 0xFF then
            return false
        end
    end
    return true
end

function M.uint_be(bytes, off0, len)
    local val = 0
    for i = 1, len do
        val = val * 256 + bytes[off0 + i]
    end
    return val
end

function M.uint_le(bytes, off0, len)
    local val = 0
    for i = len, 1, -1 do
        val = val * 256 + bytes[off0 + i]
    end
    return val
end

function M.u16_be(bytes, off0)
    return bytes[off0 + 1] * 256 + bytes[off0 + 2]
end

function M.u16_le(bytes, off0)
    return bytes[off0 + 1] + bytes[off0 + 2] * 256
end

function M.u24_be(bytes, off0)
    return bytes[off0 + 1] * 65536 + bytes[off0 + 2] * 256 + bytes[off0 + 3]
end

function M.u24_le(bytes, off0)
    return bytes[off0 + 1] + bytes[off0 + 2] * 256 + bytes[off0 + 3] * 65536
end

function M.u32_be(bytes, off0)
    return bytes[off0 + 1] * 16777216 + bytes[off0 + 2] * 65536 + bytes[off0 + 3] * 256 + bytes[off0 + 4]
end

function M.u32_le(bytes, off0)
    return bytes[off0 + 1] + bytes[off0 + 2] * 256 + bytes[off0 + 3] * 65536 + bytes[off0 + 4] * 16777216
end

function M.i32_le(bytes, off0)
    local v = M.u32_le(bytes, off0)
    if v >= 2147483648 then
        return v - 4294967296
    end
    return v
end

function M.to_signed(val, bits)
    local half = 2 ^ (bits - 1)
    if val >= half then
        return val - (half * 2)
    end
    return val
end

-- Big-endian bit extraction matching Metrodroid ImmutableByteArray.getBitsFromBuffer
function M.get_bits_be(bytes, start_bit, length)
    if length <= 0 then
        return 0
    end
    local end_bit = start_bit + length - 1
    local s_byte = math.floor(start_bit / 8)
    local s_bit = start_bit % 8
    local e_byte = math.floor(end_bit / 8)
    local e_bit = end_bit % 8

    if s_byte == e_byte then
        return band(rshift(bytes[e_byte + 1], 7 - e_bit), rshift(0xFF, 8 - length))
    end

    local ret = lshift(band(bytes[s_byte + 1], rshift(0xFF, s_bit)), ((e_byte - s_byte - 1) * 8) + (e_bit + 1))
    for i = s_byte + 1, e_byte - 1 do
        local t = lshift(bytes[i + 1], ((e_byte - i - 1) * 8) + (e_bit + 1))
        ret = bor(ret, t)
    end
    local t = rshift(bytes[e_byte + 1], 7 - e_bit)
    return bor(ret, t)
end

-- Little-endian bit extraction matching Metrodroid ImmutableByteArray.getBitsFromBufferLeBits
function M.get_bits_le(bytes, start_bit, length)
    if length <= 0 then
        return 0
    end
    local end_bit = start_bit + length - 1
    local s_byte = math.floor(start_bit / 8)
    local s_bit = start_bit % 8
    local e_byte = math.floor(end_bit / 8)
    local e_bit = end_bit % 8

    if s_byte == e_byte then
        return band(rshift(bytes[e_byte + 1], s_bit), rshift(0xFF, 8 - length))
    end

    local ret = band(rshift(bytes[s_byte + 1], s_bit), rshift(0xFF, s_bit))
    for i = s_byte + 1, e_byte - 1 do
        local t = lshift(bytes[i + 1], ((i - s_byte) * 8) - s_bit)
        ret = bor(ret, t)
    end
    local mask = lshift(1, e_bit + 1) - 1
    local t = lshift(band(bytes[e_byte + 1], mask), ((e_byte - s_byte) * 8) - s_bit)
    return bor(ret, t)
end

function M.get_bits_signed_be(bytes, start_bit, length)
    return M.to_signed(M.get_bits_be(bytes, start_bit, length), length)
end

function M.get_bits_signed_le(bytes, start_bit, length)
    return M.to_signed(M.get_bits_le(bytes, start_bit, length), length)
end

function M.get_bits_int(val, start_bit, length)
    return band(rshift(val, start_bit), lshift(1, length) - 1)
end

function M.bcd_byte(b)
    return math.floor(b / 16) * 10 + (b % 16)
end

function M.bcd_to_int(bytes, off0, len)
    local val = 0
    for i = 1, len do
        val = val * 100 + M.bcd_byte(bytes[off0 + i])
    end
    return val
end

function M.read_ascii(bytes, off0, len)
    off0 = off0 or 0
    len = len or (#bytes - off0)
    local chars = {}
    local n = 0
    for i = off0 + 1, off0 + len do
        local b = bytes[i]
        if b >= 0x20 and b <= 0x7E then
            n = n + 1
            chars[n] = string.char(b)
        end
    end
    return table.concat(chars)
end

function M.zero_pad(num, width)
    local s = string.format("%.0f", num)
    if #s < width then
        return string.rep("0", width - #s) .. s
    end
    return s
end

function M.group_string(str, sep, ...)
    local parts = {}
    local pos = 1
    local count = select("#", ...)
    for i = 1, count do
        local g = select(i, ...)
        if pos <= #str then
            parts[#parts + 1] = string.sub(str, pos, pos + g - 1)
            pos = pos + g
        end
    end
    if pos <= #str then
        parts[#parts + 1] = string.sub(str, pos)
    end
    return table.concat(parts, sep)
end

function M.luhn(digits_str)
    local sum = 0
    local dbl = true
    for i = #digits_str, 1, -1 do
        local d = tonumber(string.sub(digits_str, i, i)) or 0
        if dbl then
            d = d * 2
            if d > 9 then
                d = d - 9
            end
        end
        sum = sum + d
        dbl = not dbl
    end
    return (10 - (sum % 10)) % 10
end

return M
