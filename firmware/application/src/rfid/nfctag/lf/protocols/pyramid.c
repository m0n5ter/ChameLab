#include "pyramid.h"
#include "fsk_frame.h"

// 24-bit preamble: fifteen 0s, a 1, seven 0s, a 1 (matches Proxmark detectPyramid)
static const uint8_t PYRAMID_PREAMBLE[24] = {
    0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1,
    0, 0, 0, 0, 0, 0, 0, 1,
};

// Reads n bits MSB-first from bits[off] into an integer.
static uint32_t bits_to_u32(const uint8_t *bits, uint16_t off, uint8_t n) {
    uint32_t v = 0;
    for (uint8_t i = 0; i < n; i++) {
        v = (v << 1) | (bits[off + i] & 1u);
    }
    return v;
}

// CRC-8/Maxim (Dallas 1-Wire): poly 0x31 reflected (0x8C), init 0x00.
static uint8_t pyramid_crc8_maxim(const uint8_t *data, uint8_t len) {
    uint8_t crc = 0;
    for (uint8_t i = 0; i < len; i++) {
        crc ^= data[i];
        for (uint8_t b = 0; b < 8; b++) {
            crc = (crc & 1u) ? (uint8_t)((crc >> 1) ^ 0x8Cu) : (uint8_t)(crc >> 1);
        }
    }
    return crc;
}

// Validates the 128-bit frame in b; on success packs it MSB-first into data.
static bool pyramid_try_decode(const uint8_t *b, uint8_t *data) {
    for (uint8_t k = 0; k < sizeof(PYRAMID_PREAMBLE); k++) {
        if (b[k] != PYRAMID_PREAMBLE[k]) return false;
    }

    // Odd parity on every 8-bit group of bits 8..127 (15 groups, 7 data + 1 parity)
    for (uint16_t g = 8; g < PYRAMID_RAW_BITS; g += 8) {
        if ((__builtin_popcount(bits_to_u32(b, g, 8)) & 1u) == 0u) {
            return false;  // group must have odd parity
        }
    }

    // CRC-8/Maxim over the 13 payload bytes (bits 16..119) vs trailer (bits 120..127)
    uint8_t cs[13];
    for (uint8_t i = 0; i < 13; i++) {
        cs[i] = (uint8_t)bits_to_u32(b, (uint16_t)(16 + i * 8), 8);
    }
    if (pyramid_crc8_maxim(cs, 13) != (uint8_t)bits_to_u32(b, 120, 8)) {
        return false;
    }

    for (uint8_t i = 0; i < PYRAMID_DATA_SIZE; i++) {
        data[i] = (uint8_t)bits_to_u32(b, (uint16_t)(i * 8), 8);
    }
    return true;
}

static void *pyramid_alloc(void) {
    return fsk_frame_alloc(PYRAMID_RAW_BITS, pyramid_try_decode);
}

static nrf_pwm_sequence_t *pyramid_modulate(void *codec, uint8_t *buf) {
    (void)codec;
    return fsk_frame_modulate(buf, PYRAMID_RAW_BITS);
}

const protocol pyramid = {
    .tag_type = TAG_TYPE_FARPOINTE_PYRAMID,
    .data_size = PYRAMID_DATA_SIZE,
    .alloc = pyramid_alloc,
    .free = fsk_frame_free,
    .get_data = fsk_frame_get_data,
    .modulator = pyramid_modulate,
    .decoder = { .start = fsk_frame_start, .feed = fsk_frame_feed },
};
