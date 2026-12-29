#ifndef HF_SLOT_SETTINGS_H
#define HF_SLOT_SETTINGS_H

#include <stdbool.h>
#include <stdint.h>
#include <string.h>
#include "tag_base_type.h"

#define HF_SLOT_MF1 1u
#define HF_SLOT_MF0 2u

// The config bytes use the existing compact HF bit layout. Nonce is big endian.
typedef struct {
    uint8_t present;
    uint8_t mf1_mode;
    uint8_t mf1_flags;
    uint8_t mf0_flags;
    uint8_t nonce[4];
} hf_slot_settings_t;

static inline uint8_t hf_slot_family(tag_specific_type_t type) {
    if (type >= TAG_TYPE_MIFARE_Mini && type <= TAG_TYPE_MIFARE_4096) return HF_SLOT_MF1;
    if (type >= TAG_TYPE_NTAG_213 && type <= TAG_TYPE_NTAG_212) return HF_SLOT_MF0;
    return 0;
}

static inline uint8_t hf_slot_write_mode(uint8_t mode) {
    return mode == 4 ? 3 : mode;
}

// Called only after compact record validation. Preserve reserved bytes and all card data.
static inline void hf_slot_extract_settings(hf_slot_settings_t *settings, uint8_t *record) {
    uint8_t family = hf_slot_family((tag_specific_type_t)((uint16_t)record[2] << 8 | record[3]));
    if (!family) return;
    uint8_t *config = record + 10 + record[5] + record[9 + record[5]];
    if (family == HF_SLOT_MF1) {
        if (!(settings->present & family)) {
            settings->mf1_mode = hf_slot_write_mode(config[0]);
            settings->mf1_flags = config[1];
            memcpy(settings->nonce, config + 4, 4);
        }
        config[0] = 0;
        config[1] = 0x20; // Weak PRNG in the portable v1 placeholder
        memset(config + 4, 0, 4);
    } else {
        if (!(settings->present & family)) {
            settings->mf0_flags = (config[0] & 0x11u) | (hf_slot_write_mode((config[0] >> 1) & 7u) << 1);
        }
        config[0] &= 0xe0u;
    }
    settings->present |= family;
}

#endif
