-- MD5 (RFC 1321), salted Metrodroid key hashing, and CRC16-IBM / CRC8-NXP
local M = {}

local band = bit32.band
local bor = bit32.bor
local bxor = bit32.bxor
local bnot = bit32.bnot
local lshift = bit32.lshift
local rshift = bit32.rshift
local lrotate = bit32.lrotate

local S = {
    7, 12, 17, 22,  7, 12, 17, 22,  7, 12, 17, 22,  7, 12, 17, 22,
    5,  9, 14, 20,  5,  9, 14, 20,  5,  9, 14, 20,  5,  9, 14, 20,
    4, 11, 16, 23,  4, 11, 16, 23,  4, 11, 16, 23,  4, 11, 16, 23,
    6, 10, 15, 21,  6, 10, 15, 21,  6, 10, 15, 21,  6, 10, 15, 21,
}

local K = {
    0xd76aa478, 0xe8c7b756, 0x242070db, 0xc1bdceee,
    0xf57c0faf, 0x4787c62a, 0xa8304613, 0xfd469501,
    0x698098d8, 0x8b44f7af, 0xffff5bb1, 0x895cd7be,
    0x6b901122, 0xfd987193, 0xa679438e, 0x49b40821,
    0xf61e2562, 0xc040b340, 0x265e5a51, 0xe9b6c7aa,
    0xd62f105d, 0x02441453, 0xd8a1e681, 0xe7d3fbc8,
    0x21e1cde6, 0xc33707d6, 0xf4d50d87, 0x455a14ed,
    0xa9e3e905, 0xfcefa3f8, 0x676f02d9, 0x8d2a4c8a,
    0xfffa3942, 0x8771f681, 0x6d9d6122, 0xfde5380c,
    0xa4beea44, 0x4bdecfa9, 0xf6bb4b60, 0xbebfbc70,
    0x289b7ec6, 0xeaa127fa, 0xd4ef3085, 0x04881d05,
    0xd9d4d039, 0xe6db99e5, 0x1fa27cf8, 0xc4ac5665,
    0xf4292244, 0x432aff97, 0xab9423a7, 0xfc93a039,
    0x655b59c3, 0x8f0ccc92, 0xffeff47d, 0x85845dd1,
    0x6fa87e4f, 0xfe2ce6e0, 0xa3014314, 0x4e0811a1,
    0xf7537e82, 0xbd3af235, 0x2ad7d2bb, 0xeb86d391,
}

local function u32_add(a, b)
    return (a + b) % 4294967296
end

local function le32_hex(v)
    return string.format("%02x%02x%02x%02x",
        band(v, 0xFF),
        band(rshift(v, 8), 0xFF),
        band(rshift(v, 16), 0xFF),
        band(rshift(v, 24), 0xFF))
end

-- Computes lowercase hex MD5 of a 1-based byte array
function M.md5_bytes(msg)
    local orig_len = #msg
    local buf = {}
    for i = 1, orig_len do
        buf[i] = msg[i]
    end
    buf[orig_len + 1] = 0x80
    local pad_len = orig_len + 1
    while (pad_len % 64) ~= 56 do
        pad_len = pad_len + 1
        buf[pad_len] = 0
    end
    local bit_len = orig_len * 8
    for i = 0, 7 do
        pad_len = pad_len + 1
        buf[pad_len] = math.floor(bit_len / (2 ^ (i * 8))) % 256
    end

    local a0 = 0x67452301
    local b0 = 0xefcdab89
    local c0 = 0x98badcfe
    local d0 = 0x10325476

    local W = {}
    for chunk = 1, pad_len, 64 do
        for j = 0, 15 do
            local idx = chunk + j * 4
            W[j] = buf[idx] + buf[idx + 1] * 256 + buf[idx + 2] * 65536 + buf[idx + 3] * 16777216
        end
        local A, B, C, D = a0, b0, c0, d0
        for i = 0, 63 do
            local F, g
            if i < 16 then
                F = bor(band(B, C), band(bnot(B), D))
                g = i
            elseif i < 32 then
                F = bor(band(D, B), band(bnot(D), C))
                g = (5 * i + 1) % 16
            elseif i < 48 then
                F = bxor(B, C, D)
                g = (3 * i + 5) % 16
            else
                F = bxor(C, bor(B, bnot(D)))
                g = (7 * i) % 16
            end
            F = u32_add(u32_add(F, A), u32_add(K[i + 1], W[g]))
            A = D
            D = C
            C = B
            B = u32_add(B, lrotate(F, S[i + 1]))
        end
        a0 = u32_add(a0, A)
        b0 = u32_add(b0, B)
        c0 = u32_add(c0, C)
        d0 = u32_add(d0, D)
    end

    return le32_hex(a0) .. le32_hex(b0) .. le32_hex(c0) .. le32_hex(d0)
end

-- Computes Metrodroid key hash: lowercase hex md5(salt + key_bytes + salt)
function M.key_hash(key_bytes, salt)
    local msg = {}
    local n = 0
    for i = 1, #salt do
        n = n + 1
        msg[n] = string.byte(salt, i)
    end
    for i = 1, #key_bytes do
        n = n + 1
        msg[n] = key_bytes[i]
    end
    for i = 1, #salt do
        n = n + 1
        msg[n] = string.byte(salt, i)
    end
    return M.md5_bytes(msg)
end

-- Checks both Key A (bytes 0..5) and Key B (bytes 10..15) of a 16-byte sector trailer.
-- Returns 1-based index of matching hash, or nil if none match.
function M.check_sector_key_hash(trailer, salt, expected_hashes)
    if not trailer or #trailer < 16 then
        return nil
    end
    local key_a = { trailer[1], trailer[2], trailer[3], trailer[4], trailer[5], trailer[6] }
    local hash_a = M.key_hash(key_a, salt)
    for i = 1, #expected_hashes do
        if hash_a == expected_hashes[i] then
            return i
        end
    end
    local key_b = { trailer[11], trailer[12], trailer[13], trailer[14], trailer[15], trailer[16] }
    local hash_b = M.key_hash(key_b, salt)
    for i = 1, #expected_hashes do
        if hash_b == expected_hashes[i] then
            return i
        end
    end
    return nil
end

-- CRC16-IBM (poly 0xA001 reversed, init 0) matching Metrodroid HashUtils.calculateCRC16IBM
function M.crc16_ibm(bytes, init)
    local crc = init or 0
    for i = 1, #bytes do
        crc = bxor(crc, bytes[i])
        for _ = 1, 8 do
            if band(crc, 1) ~= 0 then
                crc = bxor(rshift(crc, 1), 0xA001)
            else
                crc = rshift(crc, 1)
            end
        end
    end
    return band(crc, 0xFFFF)
end

return M
