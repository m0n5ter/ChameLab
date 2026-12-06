#pragma once

#include <stdbool.h>
#include <stdint.h>

#include "tag_base_type.h"

// The slot's own card occupies the first 16 bytes. Both v4 (timed cycling) and
// v5 store the same typed extra cards at byte 24 (152 bytes total). v6 appends
// per-card LF carrier frequencies (uint32_t big-endian Hz, 0 = default 125 kHz)
// for all 8 card slots at bytes 152..183 (184 bytes total) and allows count=1
// when the slot's own card uses a non-default frequency.
#define LF_MAX_TAG_ID_SIZE 16
#define LF_CYCLE_MAX 8
#define LF_CYCLE_MARKER 16
#define LF_CYCLE_VERSION 17
#define LF_CYCLE_COUNT 18
#define LF_CYCLE_MODE 19
#define LF_CYCLE_BURSTS 20
#define LF_CYCLE_SILENCE 21
#define LF_CYCLE_EXTRAS 24
#define LF_CYCLE_ENTRY_SIZE (2 + LF_MAX_TAG_ID_SIZE)
#define LF_CYCLE_SIZE_V5 152
#define LF_CYCLE_FREQS 152
#define LF_CYCLE_FREQ_SIZE 4
#define LF_CYCLE_SIZE (LF_CYCLE_FREQS + LF_CYCLE_MAX * LF_CYCLE_FREQ_SIZE)

#define LF_FREQ_DEFAULT_HZ 125000UL
#define LF_FREQ_MIN_HZ 100000UL
#define LF_FREQ_MAX_HZ 160000UL

// Next card on each field appearance (one steady card per tap).
#define LF_CYCLE_MODE_PER_FIELD 0
// Cards in turn while the field is present, `bursts` per card and `silence` between cards.
#define LF_CYCLE_MODE_WHILE_PRESENT 1
#define LF_CYCLE_BURSTS_MAX 10
// In 100 ms units.
#define LF_CYCLE_SILENCE_MAX 30

typedef struct {
    uint8_t mode;
    uint8_t bursts;
    uint8_t silence;
} lf_cycle_settings_t;

// Emulator data size of an LF tag type; 0 if the type is not emulated.
uint16_t lf_tag_id_size(tag_specific_type_t type);
bool lf_freq_valid(uint32_t freq_hz);
uint32_t lf_freq_normalize(uint32_t freq_hz);
bool lf_cycle_valid(const uint8_t *data, uint16_t length);
bool lf_cycle_has_list(const uint8_t *data, uint16_t length);
// Validates the record before flash save and upgrades v4->v5 (or keeps v6) in place.
bool lf_cycle_prepare_save(uint8_t *data, uint16_t length);
// The settings of a valid multi-card list (out-of-range values fall back to the defaults);
// the defaults (per field, one burst, no silence) for anything else.
lf_cycle_settings_t lf_cycle_settings(const uint8_t *data, uint16_t length);
bool lf_cycle_settings_valid(lf_cycle_settings_t settings);
// Stores settings into a v5/v6 record.
void lf_cycle_store_settings(uint8_t *data, lf_cycle_settings_t settings);
// Per-card frequency in Hz (returns LF_FREQ_DEFAULT_HZ for legacy records or index out of range).
uint32_t lf_cycle_freq(const uint8_t *data, uint16_t length, uint8_t index);
void lf_cycle_store_freq(uint8_t *data, uint8_t index, uint32_t freq_hz);
bool lf_cycle_has_custom_freqs(const uint8_t *data, uint16_t length);
