#include "paradox.h"
#include "fsk_frame.h"

// 0x0F preamble, 44 Manchester pairs (01=0, 10=1), and CRC-8/Maxim.
// The checksum covers the first 34 decoded bits in their on-air Manchester
// form, preceded by a zero nibble. The two final decoded bits are 11.
static bool paradox_try_decode(const uint8_t *bits, uint8_t *data) {
    // Check the preamble before packing a candidate at every bit offset.
    if (bits[0] || bits[1] || bits[2] || bits[3] || !bits[4] || !bits[5] || !bits[6] || !bits[7]) return false;
    uint8_t frame[PARADOX_DATA_SIZE] = {0};
    for (uint8_t i = 0; i < PARADOX_RAW_BITS; i++) {
        frame[i / 8] = (uint8_t)((frame[i / 8] << 1) | bits[i]);
    }
    if ((frame[11] & 0x0F) != 0x0A) return false;

    for (uint8_t i = 8; i < PARADOX_RAW_BITS; i += 2) {
        if (bits[i] == bits[i + 1]) return false;
    }

    uint8_t crc = 0;
    for (uint8_t i = 1; i <= 9; i++) {
        uint8_t high = i == 1 ? 0 : (uint8_t)(frame[i - 1] << 4);
        crc ^= high | (frame[i] >> 4);
        for (uint8_t j = 0; j < 8; j++) {
            crc = (crc >> 1) ^ ((crc & 1u) ? 0x8Cu : 0u);
        }
    }
    crc ^= 0x06;
    uint8_t received = 0;
    for (uint8_t i = 76; i < 92; i += 2) {
        received = (uint8_t)((received << 1) | bits[i]);
    }
    if (crc != received) return false;

    for (uint8_t i = 0; i < PARADOX_DATA_SIZE; i++) data[i] = frame[i];
    return true;
}

static void *paradox_alloc(void) {
    return fsk_frame_alloc(PARADOX_RAW_BITS, paradox_try_decode);
}

static nrf_pwm_sequence_t *paradox_modulate(void *codec, uint8_t *buf) {
    (void)codec;
    return fsk_frame_modulate(buf, PARADOX_RAW_BITS);
}

const protocol paradox = {
    .tag_type = TAG_TYPE_PARADOX,
    .data_size = PARADOX_DATA_SIZE,
    .alloc = paradox_alloc,
    .free = fsk_frame_free,
    .get_data = fsk_frame_get_data,
    .modulator = paradox_modulate,
    .decoder = { .start = fsk_frame_start, .feed = fsk_frame_feed },
};
