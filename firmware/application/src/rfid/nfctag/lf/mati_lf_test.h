#pragma once

#include <stdint.h>

// Dedicated VK_Mati firmware: fixed read-only LF profiles, never a release default.
#define MATI_LF_TEST 1
#define MATI_LF_TEST_ID {0x21, 0x00, 0xA9, 0x25, 0xAE}
#define MATI_LF_TEST_SLOT_MASK (7u << 1)

static inline uint32_t mati_lf_test_frequency_hz(uint8_t slot) {
    static const uint32_t frequencies[8] = {
        120000, 122000, 124000, 125000, 126000, 128000, 130000, 134831
    };
    return frequencies[slot & 7];
}

static inline uint16_t mati_lf_test_bit_ticks(uint8_t slot) {
    uint32_t hz = mati_lf_test_frequency_hz(slot);
    // 16 MHz PWM, RF/64. Round the half-bit so both halves are identical.
    return (uint16_t)(2u * ((16000000u * 32u + hz / 2u) / hz));
}

static inline const char *mati_lf_test_slot_name(uint8_t slot) {
    static const char *const names[8] = {
        "Mati 120 kHz", "Mati 122 kHz", "Mati 124 kHz", "Mati 125 kHz",
        "Mati 126 kHz", "Mati 128 kHz", "Mati 130 kHz", "Mati 134.83 kHz"
    };
    return names[slot & 7];
}
