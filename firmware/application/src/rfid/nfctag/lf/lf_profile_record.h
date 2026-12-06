#pragma once

#include <stdbool.h>
#include <stdint.h>

#include "lf_cycle_record.h"

#define LF_PROFILE_RECORD_VERSION 1
#define LF_PROFILE_RECORD_HEADER_SIZE 12
#define LF_PROFILE_RECORD_MAX_CARDS LF_CYCLE_MAX
#define LF_PROFILE_RECORD_ENTRY_SIZE (2 + LF_MAX_TAG_ID_SIZE + 1)
#define LF_PROFILE_RECORD_MAX_SIZE \
    (LF_PROFILE_RECORD_HEADER_SIZE + LF_PROFILE_RECORD_MAX_CARDS * LF_PROFILE_RECORD_ENTRY_SIZE)
#define LF_PROFILE_STANDARD 0
#define LF_PROFILE_MAX_VALUE 8

typedef struct {
    tag_specific_type_t type;
    uint8_t id[LF_MAX_TAG_ID_SIZE];
    uint8_t profile;
} lf_profile_card_t;

uint16_t lf_profile_record_size(uint8_t count);
bool lf_profile_record_encode(uint8_t *out, uint16_t capacity, const lf_profile_card_t *cards,
                              uint8_t count, uint16_t *length_out);
bool lf_profile_record_decode(const uint8_t *data, uint16_t length, lf_profile_card_t *cards,
                              uint8_t *count_out);
bool lf_profile_record_matches(const lf_profile_card_t *stored, uint8_t stored_count,
                               const lf_profile_card_t *current, uint8_t current_count);
// Resolves to the stored profiles only when the complete ordered identity list matches.
// Missing, invalid and mismatched records return Standard values for every current card.
bool lf_profile_record_resolve(const uint8_t *data, uint16_t length,
                               const lf_profile_card_t *current, uint8_t current_count,
                               lf_profile_card_t *resolved);
// Reorders/adds/removes profiles by card identity. Unmatched new cards use Standard.
void lf_profile_record_reconcile(const uint8_t *data, uint16_t length,
                                 const lf_profile_card_t *current, uint8_t current_count,
                                 lf_profile_card_t *reconciled);

