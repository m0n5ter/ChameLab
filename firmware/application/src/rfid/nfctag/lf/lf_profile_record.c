#include "lf_profile_record.h"

#include <string.h>

static const uint8_t m_magic[4] = {'L', 'F', 'P', 'R'};

uint16_t lf_profile_record_size(uint8_t count) {
    return count <= LF_PROFILE_RECORD_MAX_CARDS
        ? LF_PROFILE_RECORD_MAX_SIZE
        : 0;
}

static uint32_t crc32_record(const uint8_t *data, uint16_t length) {
    uint32_t crc = 0xFFFFFFFFu;
    // The CRC field (bytes 8..11) is excluded from the checksum.
    for (uint16_t i = 0; i < length; i++) {
        if (i >= 8 && i < 12) continue;
        crc ^= data[i];
        for (uint8_t bit = 0; bit < 8; bit++)
            crc = (crc >> 1) ^ (0xEDB88320u & (uint32_t)-(int32_t)(crc & 1u));
    }
    return crc ^ 0xFFFFFFFFu;
}

static void put_u32_be(uint8_t *out, uint32_t value) {
    out[0] = (uint8_t)(value >> 24);
    out[1] = (uint8_t)(value >> 16);
    out[2] = (uint8_t)(value >> 8);
    out[3] = (uint8_t)value;
}

static uint32_t get_u32_be(const uint8_t *data) {
    return ((uint32_t)data[0] << 24) | ((uint32_t)data[1] << 16) |
           ((uint32_t)data[2] << 8) | data[3];
}

static bool card_valid(const lf_profile_card_t *card) {
    uint16_t id_size = lf_tag_id_size(card->type);
    if (id_size == 0 || id_size > LF_MAX_TAG_ID_SIZE || card->profile > LF_PROFILE_MAX_VALUE) return false;
    for (uint16_t i = id_size; i < LF_MAX_TAG_ID_SIZE; i++)
        if (card->id[i] != 0) return false;
    return true;
}

static bool same_identity(const lf_profile_card_t *a, const lf_profile_card_t *b) {
    return a->type == b->type && memcmp(a->id, b->id, LF_MAX_TAG_ID_SIZE) == 0;
}

static bool cards_valid(const lf_profile_card_t *cards, uint8_t count) {
    if (count > LF_PROFILE_RECORD_MAX_CARDS || (count && cards == NULL)) return false;
    for (uint8_t i = 0; i < count; i++) {
        if (!card_valid(&cards[i])) return false;
        // Duplicate legacy cycle identities can only be represented safely when all copies
        // have Standard timing; custom values would be ambiguous.
        for (uint8_t j = 0; j < i; j++)
            if (same_identity(&cards[i], &cards[j]) &&
                (cards[i].profile != LF_PROFILE_STANDARD || cards[j].profile != LF_PROFILE_STANDARD))
                return false;
    }
    return true;
}

bool lf_profile_record_encode(uint8_t *out, uint16_t capacity, const lf_profile_card_t *cards,
                              uint8_t count, uint16_t *length_out) {
    uint16_t length = lf_profile_record_size(count);
    if (length_out) *length_out = 0;
    if (length == 0 || capacity < length || out == NULL || !cards_valid(cards, count)) return false;
    memset(out, 0, length);
    memcpy(out, m_magic, sizeof(m_magic));
    out[4] = LF_PROFILE_RECORD_VERSION;
    out[5] = count;
    for (uint8_t i = 0; i < count; i++) {
        uint8_t *entry = out + LF_PROFILE_RECORD_HEADER_SIZE + i * LF_PROFILE_RECORD_ENTRY_SIZE;
        entry[0] = (uint8_t)((uint16_t)cards[i].type >> 8);
        entry[1] = (uint8_t)cards[i].type;
        memcpy(entry + 2, cards[i].id, LF_MAX_TAG_ID_SIZE);
        entry[2 + LF_MAX_TAG_ID_SIZE] = cards[i].profile;
    }
    put_u32_be(out + 8, crc32_record(out, length));
    if (length_out) *length_out = length;
    return true;
}

bool lf_profile_record_decode(const uint8_t *data, uint16_t length, lf_profile_card_t *cards,
                              uint8_t *count_out) {
    if (count_out) *count_out = 0;
    if (data == NULL || length < LF_PROFILE_RECORD_HEADER_SIZE ||
        memcmp(data, m_magic, sizeof(m_magic)) != 0 ||
        data[4] != LF_PROFILE_RECORD_VERSION || data[6] != 0 || data[7] != 0 ||
        length != lf_profile_record_size(data[5]) || get_u32_be(data + 8) != crc32_record(data, length))
        return false;

    uint8_t count = data[5];
    lf_profile_card_t decoded[LF_PROFILE_RECORD_MAX_CARDS];
    memset(decoded, 0, sizeof(decoded));
    for (uint8_t i = 0; i < count; i++) {
        const uint8_t *entry = data + LF_PROFILE_RECORD_HEADER_SIZE + i * LF_PROFILE_RECORD_ENTRY_SIZE;
        decoded[i].type = (tag_specific_type_t)(((uint16_t)entry[0] << 8) | entry[1]);
        memcpy(decoded[i].id, entry + 2, LF_MAX_TAG_ID_SIZE);
        decoded[i].profile = entry[2 + LF_MAX_TAG_ID_SIZE];
    }
    for (uint8_t i = count; i < LF_PROFILE_RECORD_MAX_CARDS; i++) {
        const uint8_t *entry = data + LF_PROFILE_RECORD_HEADER_SIZE + i * LF_PROFILE_RECORD_ENTRY_SIZE;
        for (uint8_t j = 0; j < LF_PROFILE_RECORD_ENTRY_SIZE; j++)
            if (entry[j] != 0) return false;
    }
    if (!cards_valid(decoded, count)) return false;
    if (count && cards) memcpy(cards, decoded, count * sizeof(decoded[0]));
    if (count_out) *count_out = count;
    return true;
}

bool lf_profile_record_matches(const lf_profile_card_t *stored, uint8_t stored_count,
                               const lf_profile_card_t *current, uint8_t current_count) {
    if (stored_count != current_count || !cards_valid(stored, stored_count) ||
        !cards_valid(current, current_count)) return false;
    for (uint8_t i = 0; i < current_count; i++)
        if (!same_identity(&stored[i], &current[i])) return false;
    return true;
}

bool lf_profile_record_resolve(const uint8_t *data, uint16_t length,
                               const lf_profile_card_t *current, uint8_t current_count,
                               lf_profile_card_t *resolved) {
    if (!cards_valid(current, current_count) || (current_count && resolved == NULL)) return false;
    lf_profile_card_t stored[LF_PROFILE_RECORD_MAX_CARDS];
    uint8_t stored_count = 0;
    bool exact = lf_profile_record_decode(data, length, stored, &stored_count) &&
                 lf_profile_record_matches(stored, stored_count, current, current_count);
    for (uint8_t i = 0; i < current_count; i++) {
        resolved[i] = current[i];
        resolved[i].profile = exact ? stored[i].profile : LF_PROFILE_STANDARD;
    }
    return exact;
}

void lf_profile_record_reconcile(const uint8_t *data, uint16_t length,
                                 const lf_profile_card_t *current, uint8_t current_count,
                                 lf_profile_card_t *reconciled) {
    if (!cards_valid(current, current_count) || (current_count && reconciled == NULL)) return;
    lf_profile_card_t previous[LF_PROFILE_RECORD_MAX_CARDS];
    uint8_t previous_count = 0;
    bool previous_valid = lf_profile_record_decode(data, length, previous, &previous_count);
    for (uint8_t i = 0; i < current_count; i++)
        for (uint8_t j = 0; j < i; j++)
            if (same_identity(&current[i], &current[j])) {
                for (uint8_t k = 0; k < current_count; k++) {
                    reconciled[k] = current[k];
                    reconciled[k].profile = LF_PROFILE_STANDARD;
                }
                return;
            }
    for (uint8_t i = 0; i < current_count; i++) {
        reconciled[i] = current[i];
        reconciled[i].profile = LF_PROFILE_STANDARD;
        if (!previous_valid) continue;
        for (uint8_t j = 0; j < previous_count; j++) {
            if (same_identity(&current[i], &previous[j])) {
                reconciled[i].profile = previous[j].profile;
                break;
            }
        }
    }
}
