#include <assert.h>
#include <stdio.h>
#include <string.h>

#include "lf_profile_record.h"
#include "lf_emulation_timing.h"

uint16_t lf_tag_id_size(tag_specific_type_t type) {
    switch (type) {
        case TAG_TYPE_EM410X: return 5;
        case TAG_TYPE_EM410X_ELECTRA: return 13;
        case TAG_TYPE_HID_PROX: return 13;
        case TAG_TYPE_IOPROX: return 5;
        case TAG_TYPE_FARPOINTE_PYRAMID: return 16;
        case TAG_TYPE_IDTECK: return 8;
        default: return 0;
    }
}

static void set_card(lf_profile_card_t *card, tag_specific_type_t type, uint8_t seed, uint8_t profile) {
    memset(card, 0, sizeof(*card));
    card->type = type;
    for (uint16_t i = 0; i < lf_tag_id_size(type); i++) card->id[i] = (uint8_t)(seed + i);
    card->profile = profile;
}

static void encode(const lf_profile_card_t *cards, uint8_t count, uint8_t *record) {
    uint16_t length = 0;
    assert(lf_profile_record_encode(record, LF_PROFILE_RECORD_MAX_SIZE, cards, count, &length));
    assert(length == LF_PROFILE_RECORD_MAX_SIZE);
}

static void test_empty_and_legacy_missing_records(void) {
    uint8_t record[LF_PROFILE_RECORD_MAX_SIZE], count = 99;
    lf_profile_card_t decoded[LF_PROFILE_RECORD_MAX_CARDS];
    assert(lf_profile_record_size(0) == LF_PROFILE_RECORD_MAX_SIZE);
    encode(NULL, 0, record);
    assert(lf_profile_record_decode(record, sizeof(record), decoded, &count));
    assert(count == 0);

    lf_profile_card_t current[1], resolved[1];
    set_card(&current[0], TAG_TYPE_EM410X, 1, LF_PROFILE_STANDARD);
    assert(!lf_profile_record_resolve(NULL, 0, current, 1, resolved));
    assert(resolved[0].profile == LF_PROFILE_STANDARD);
}

static void test_roundtrip_all_profiles_and_eight_cards(void) {
    static const tag_specific_type_t types[] = {
        TAG_TYPE_EM410X, TAG_TYPE_EM410X_ELECTRA, TAG_TYPE_HID_PROX, TAG_TYPE_IOPROX,
        TAG_TYPE_FARPOINTE_PYRAMID, TAG_TYPE_IDTECK, TAG_TYPE_EM410X, TAG_TYPE_EM410X_ELECTRA
    };
    lf_profile_card_t cards[LF_PROFILE_RECORD_MAX_CARDS], decoded[LF_PROFILE_RECORD_MAX_CARDS];
    for (uint8_t i = 0; i < LF_PROFILE_RECORD_MAX_CARDS; i++)
        set_card(&cards[i], types[i], (uint8_t)(i * 20 + 1), i);
    cards[7].profile = LF_PROFILE_MAX_VALUE;
    uint8_t record[LF_PROFILE_RECORD_MAX_SIZE], count = 0;
    encode(cards, LF_PROFILE_RECORD_MAX_CARDS, record);
    assert(lf_profile_record_decode(record, sizeof(record), decoded, &count));
    assert(count == LF_PROFILE_RECORD_MAX_CARDS);
    assert(lf_profile_record_matches(decoded, count, cards, count));
    for (uint8_t i = 0; i < count; i++) {
        assert(decoded[i].profile == cards[i].profile);
        assert(decoded[i].type == cards[i].type);
        assert(memcmp(decoded[i].id, cards[i].id, LF_MAX_TAG_ID_SIZE) == 0);
    }
}

static void test_corruption_and_bad_fields_fall_back_to_standard(void) {
    lf_profile_card_t cards[2], resolved[2];
    set_card(&cards[0], TAG_TYPE_EM410X, 4, 8);
    set_card(&cards[1], TAG_TYPE_HID_PROX, 40, 4);
    uint8_t record[LF_PROFILE_RECORD_MAX_SIZE];
    encode(cards, 2, record);

    uint8_t corrupted[LF_PROFILE_RECORD_MAX_SIZE];
    memcpy(corrupted, record, sizeof(corrupted));
    corrupted[LF_PROFILE_RECORD_HEADER_SIZE + LF_PROFILE_RECORD_ENTRY_SIZE + 3] ^= 0x40;
    assert(!lf_profile_record_resolve(corrupted, sizeof(corrupted), cards, 2, resolved));
    assert(resolved[0].profile == LF_PROFILE_STANDARD && resolved[1].profile == LF_PROFILE_STANDARD);

    memcpy(corrupted, record, sizeof(corrupted));
    corrupted[4] = 2;
    assert(!lf_profile_record_decode(corrupted, sizeof(corrupted), resolved, NULL));
    memcpy(corrupted, record, sizeof(corrupted));
    corrupted[5] = 9;
    assert(!lf_profile_record_decode(corrupted, sizeof(corrupted), resolved, NULL));
    memcpy(corrupted, record, sizeof(corrupted));
    corrupted[LF_PROFILE_RECORD_HEADER_SIZE + 2 + LF_MAX_TAG_ID_SIZE] = 9;
    // Update CRC is intentionally omitted: both the invalid profile and checksum are rejected.
    assert(!lf_profile_record_decode(corrupted, sizeof(corrupted), resolved, NULL));
}

static void test_mismatch_reorder_reconcile_and_add_remove(void) {
    lf_profile_card_t stored[3], reordered[3], resolved[4], reconciled[4];
    set_card(&stored[0], TAG_TYPE_EM410X, 1, 8);
    set_card(&stored[1], TAG_TYPE_HID_PROX, 30, 2);
    set_card(&stored[2], TAG_TYPE_IDTECK, 60, 6);
    uint8_t record[LF_PROFILE_RECORD_MAX_SIZE];
    encode(stored, 3, record);

    reordered[0] = stored[2];
    reordered[1] = stored[0];
    reordered[2] = stored[1];
    assert(!lf_profile_record_resolve(record, sizeof(record), reordered, 3, resolved));
    for (uint8_t i = 0; i < 3; i++) assert(resolved[i].profile == LF_PROFILE_STANDARD);

    lf_profile_record_reconcile(record, sizeof(record), reordered, 3, reconciled);
    assert(reconciled[0].profile == 6 && reconciled[1].profile == 8 && reconciled[2].profile == 2);
    assert(lf_emulation_profile_counter_top(reconciled[1].type, reconciled[1].profile) == 7594);
    assert(lf_emulation_profile_counter_top(reconciled[2].type, reconciled[2].profile) == 0);
    set_card(&reconciled[3], TAG_TYPE_IOPROX, 90, LF_PROFILE_STANDARD);
    lf_profile_record_reconcile(record, sizeof(record), reconciled, 4, resolved);
    assert(resolved[0].profile == 6 && resolved[1].profile == 8 && resolved[2].profile == 2);
    assert(resolved[3].profile == LF_PROFILE_STANDARD);

    lf_profile_card_t different[3];
    memcpy(different, stored, sizeof(different));
    different[1].id[0] ^= 0x80;
    assert(!lf_profile_record_resolve(record, sizeof(record), different, 3, resolved));
    assert(resolved[0].profile == LF_PROFILE_STANDARD && resolved[1].profile == LF_PROFILE_STANDARD);
}

static void test_multiple_slots_reload_after_restart(void) {
    uint8_t flash[8][LF_PROFILE_RECORD_MAX_SIZE];
    lf_profile_card_t cards[8][2], decoded[LF_PROFILE_RECORD_MAX_CARDS];
    for (uint8_t slot = 0; slot < 8; slot++) {
        set_card(&cards[slot][0], TAG_TYPE_EM410X, (uint8_t)(slot * 10), (uint8_t)(slot + 1));
        set_card(&cards[slot][1], TAG_TYPE_HID_PROX, (uint8_t)(slot * 10 + 3), (uint8_t)(8 - slot));
        encode(cards[slot], 2, flash[slot]);
    }
    // This second pass models loading each independent FDS file after a device restart.
    for (uint8_t slot = 0; slot < 8; slot++) {
        uint8_t count = 0;
        assert(lf_profile_record_decode(flash[slot], sizeof(flash[slot]), decoded, &count));
        assert(count == 2 && lf_profile_record_matches(decoded, count, cards[slot], count));
        assert(decoded[0].profile == slot + 1 && decoded[1].profile == 8 - slot);
    }
}

static void test_em410x_profile_timing(void) {
    static const uint16_t expected_counter_tops[] = {
        0, 8534, 8394, 8258, 8192, 8126, 8000, 7876, 7594
    };
    for (uint8_t profile = 0; profile <= LF_PROFILE_MAX_VALUE; profile++)
        assert(lf_emulation_profile_counter_top(TAG_TYPE_EM410X, profile) == expected_counter_tops[profile]);
    assert(lf_emulation_profile_counter_top(TAG_TYPE_EM410X, 9) == 0);
    assert(lf_emulation_profile_counter_top(TAG_TYPE_EM410X, 255) == 0);
    assert(lf_emulation_profile_counter_top(TAG_TYPE_EM410X_ELECTRA, LF_PROFILE_MAX_VALUE) == 0);
    assert(lf_emulation_profile_counter_top(TAG_TYPE_HID_PROX, LF_PROFILE_MAX_VALUE) == 0);
    assert(lf_emulation_profile_counter_top(TAG_TYPE_EM410X_16, LF_PROFILE_MAX_VALUE) == 0);
    assert(lf_emulation_profile_counter_top(TAG_TYPE_EM410X_32, LF_PROFILE_MAX_VALUE) == 0);
    assert(lf_emulation_profile_counter_top(TAG_TYPE_EM410X_64, LF_PROFILE_MAX_VALUE) == 0);
}

int main(void) {
    test_empty_and_legacy_missing_records();
    test_roundtrip_all_profiles_and_eight_cards();
    test_corruption_and_bad_fields_fall_back_to_standard();
    test_mismatch_reorder_reconcile_and_add_remove();
    test_multiple_slots_reload_after_restart();
    test_em410x_profile_timing();
    puts("LF profile records and EM410X timing: validation, fallback, reconciliation, eight cards and all profiles passed");
    return 0;
}
