#include "lf_emulation_timing.h"

uint16_t lf_emulation_profile_counter_top(tag_specific_type_t type, uint8_t profile) {
    static const uint32_t frequencies_hz[] = {
        0, 120000, 122000, 124000, 125000, 126000, 128000, 130000, 134831
    };
    // EM410X's normal 64-bit encoder is the only modulator verified with custom timing.
    if (type != TAG_TYPE_EM410X || profile == 0 ||
        profile >= sizeof(frequencies_hz) / sizeof(frequencies_hz[0])) return 0;

    uint32_t frequency_hz = frequencies_hz[profile];
    // Same 16 MHz, RF/64 rounded half-bit timing as VK_Mati's tested waveform.
    return (uint16_t)(2u * ((16000000u * 32u + frequency_hz / 2u) / frequency_hz));
}
