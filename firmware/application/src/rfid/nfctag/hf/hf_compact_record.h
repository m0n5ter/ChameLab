#ifndef HF_COMPACT_RECORD_H
#define HF_COMPACT_RECORD_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

// These are serialized fields, independent of the firmware's in-memory ABI.
#define HF_COMPACT_MAX_PAYLOAD 4096
#define HF_COMPACT_MAX_RECORD 4416

typedef struct {
    uint16_t type;
    uint8_t uid_size;
    uint8_t uid[10];
    uint8_t atqa[2];
    uint8_t sak;
    uint8_t ats_size;
    uint8_t ats[255];
    uint8_t config[4];
    uint8_t nonce[4];
    // Classic blocks, NTAG pages (including emulator extensions), packed APDU
    // entries, or packed SEOS fields, according to type.
    uint16_t payload_size;
    uint8_t payload[HF_COMPACT_MAX_PAYLOAD];
} hf_compact_card_t;

uint16_t hf_compact_memory_size(uint16_t type);
bool hf_compact_defaults(uint16_t type, uint8_t *memory, size_t capacity);
// A zero return indicates invalid data or insufficient output capacity.
size_t hf_compact_encode(const hf_compact_card_t *card, uint8_t *out, size_t capacity);
// Accepts up to three zero padding bytes from FDS word alignment.
bool hf_compact_decode(const uint8_t *record, size_t length, hf_compact_card_t *card);

#endif
