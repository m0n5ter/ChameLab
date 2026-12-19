#include "profile_store.h"
#include "hf_compact_record.h"
#include "lf_cycle_record.h"
#include <assert.h>
#include <stdlib.h>
#include <stdio.h>
#include <string.h>

typedef struct { bool valid; unsigned opened; fds_header_t header; uint8_t *data; } record_t;
static record_t records[1024];
static int fail_after = -1;
static unsigned writes;
static size_t capacity = 171864;

void bsp_wdt_feed(void) { }
bool hf_storage_validate_record(const uint8_t *data, uint16_t length) {
    hf_compact_card_t card;
    return hf_compact_decode(data, length, &card);
}
uint16_t lf_tag_id_size(tag_specific_type_t type) { return type == 100 ? 5 : type == 200 ? 13 : 0; }

static size_t used(void) {
    size_t bytes = 0;
    for (unsigned i = 0; i < 1024; i++) if (records[i].valid) bytes += 12 + records[i].header.length_words * 4;
    return bytes;
}
static void reset(void) {
    for (unsigned i = 0; i < 1024; i++) { assert(!records[i].opened); free(records[i].data); }
    memset(records, 0, sizeof(records));
    fail_after = -1; capacity = 171864; writes = 0;
    profile_store_cleanup();
}
ret_code_t fds_record_find(uint16_t file, uint16_t key, fds_record_desc_t *desc, fds_find_token_t *token) {
    for (unsigned i = token->index; i < 1024; i++) if (records[i].valid && records[i].header.file_id == file && records[i].header.record_key == key) {
        desc->index = i; token->index = i + 1; return NRF_SUCCESS;
    }
    return FDS_ERR_NOT_FOUND;
}
ret_code_t fds_record_find_in_file(uint16_t file, fds_record_desc_t *desc, fds_find_token_t *token) {
    for (unsigned i = token->index; i < 1024; i++) if (records[i].valid && records[i].header.file_id == file) {
        desc->index = i; token->index = i + 1; return NRF_SUCCESS;
    }
    return FDS_ERR_NOT_FOUND;
}
ret_code_t fds_record_open(fds_record_desc_t *desc, fds_flash_record_t *record) {
    if (!records[desc->index].valid) return FDS_ERR_NOT_FOUND;
    records[desc->index].opened++;
    record->p_header = &records[desc->index].header; record->p_data = records[desc->index].data;
    return NRF_SUCCESS;
}
ret_code_t fds_record_close(fds_record_desc_t *desc) {
    assert(records[desc->index].opened); records[desc->index].opened--; return NRF_SUCCESS;
}
bool fds_is_exists(uint16_t file, uint16_t key) {
    fds_record_desc_t desc; fds_find_token_t token = {0};
    return fds_record_find(file, key, &desc, &token) == NRF_SUCCESS;
}
bool fds_read_sync(uint16_t file, uint16_t key, uint16_t *size, uint8_t *data) {
    fds_record_desc_t desc; fds_find_token_t token = {0};
    if (fds_record_find(file, key, &desc, &token) != NRF_SUCCESS) return false;
    unsigned bytes = records[desc.index].header.length_words * 4;
    if (bytes > *size) return false;
    memcpy(data, records[desc.index].data, bytes); *size = bytes; return true;
}
ret_code_t fds_write_sync_result(uint16_t file, uint16_t key, uint16_t size, void *data) {
    unsigned padded = (size + 3) & ~3u;
    if ((fail_after >= 0 && (int)writes++ == fail_after) || used() + 12 + padded > capacity) return FDS_ERR_NO_SPACE_IN_FLASH;
    unsigned target = 1024;
    for (unsigned i = 0; i < 1024; i++) if (records[i].valid && records[i].header.file_id == file && records[i].header.record_key == key) { target = i; break; }
    if (target == 1024) for (unsigned i = 0; i < 1024; i++) if (!records[i].valid) { target = i; break; }
    assert(target < 1024 && !records[target].opened);
    uint8_t *copy = calloc(1, padded); assert(copy); memcpy(copy, data, size);
    free(records[target].data);
    records[target] = (record_t){true, 0, {key, padded / 4, file, 0, target}, copy};
    return NRF_SUCCESS;
}
int fds_delete_sync(uint16_t file, uint16_t key) {
    fds_record_desc_t desc; fds_find_token_t token = {0};
    if (fds_record_find(file, key, &desc, &token) != NRF_SUCCESS) return 0;
    assert(!records[desc.index].opened); free(records[desc.index].data); memset(&records[desc.index], 0, sizeof(record_t)); return 1;
}

static void lf_cards(uint8_t *data, unsigned count, unsigned seed) {
    memset(data, 0, count * 22);
    for (unsigned i = 0; i < count; i++) {
        data[i * 22 + 1] = 100;
        data[i * 22 + 2] = seed;
        data[i * 22 + 3] = i >> 8;
        data[i * 22 + 4] = i;
        data[i * 22 + 18] = 0; data[i * 22 + 19] = 1; data[i * 22 + 20] = 232; data[i * 22 + 21] = 72;
    }
}
static ret_code_t save_lf(uint8_t slot, uint32_t revision, uint16_t count, uint16_t selected, const uint8_t *cards) {
    ret_code_t result = NRF_SUCCESS;
    for (unsigned start = 0; start < (count ? count : 1); start += 32) {
        unsigned entries = count - start; if (entries > 32) entries = 32;
        result = profile_list_page(slot, TAG_SENSE_LF, revision, count, selected, start, entries, cards + start * 22);
        if (result != NRF_SUCCESS) break;
    }
    return result;
}

static void test_large_lf_and_selection(void) {
    reset();
    uint8_t cards[300 * 22]; lf_cards(cards, 300, 17);
    assert(save_lf(0, 0, 300, 299, cards) == NRF_SUCCESS);
    profile_list_info_t info;
    assert(profile_list_info(0, TAG_SENSE_LF, &info));
    assert(info.count == 300 && info.selected == 299 && info.revision == 1);
    for (unsigned i = 0; i < 300; i++) {
        uint8_t entry[22]; assert(profile_lf_entry(0, i, entry)); assert(!memcmp(entry, cards + i * 22, 22));
    }
    assert(profile_list_select(0, TAG_SENSE_LF, 0, 0) == NRF_ERROR_INVALID_STATE);
    assert(profile_list_select(0, TAG_SENSE_LF, 1, 256) == NRF_SUCCESS);
    profile_store_cleanup();
    assert(profile_list_info(0, TAG_SENSE_LF, &info) && info.selected == 256 && info.revision == 2);
    assert(save_lf(0, 2, 0, 0, cards) == NRF_SUCCESS);
    assert(profile_list_info(0, TAG_SENSE_LF, &info) && info.count == 0);
    assert(used() == 24);
}

static void test_power_loss_and_full_flash(void) {
    uint8_t old[3 * 22], next[96 * 22]; lf_cards(old, 3, 31); lf_cards(next, 96, 47);
    for (unsigned failure = 0; failure < 4; failure++) {
        reset(); assert(save_lf(0, 0, 3, 2, old) == NRF_SUCCESS);
        size_t baseline = used(); writes = 0; fail_after = failure;
        assert(save_lf(0, 1, 96, 95, next) == FDS_ERR_NO_SPACE_IN_FLASH);
        profile_list_info_t info; assert(profile_list_info(0, TAG_SENSE_LF, &info));
        assert(info.count == 3 && info.selected == 2 && info.revision == 1);
        uint8_t entry[22]; assert(profile_lf_entry(0, 2, entry)); assert(!memcmp(entry, old + 44, 22));
        fail_after = -1; profile_store_cleanup(); assert(used() == baseline);
    }
    reset(); assert(save_lf(0, 0, 3, 0, old) == NRF_SUCCESS);
    capacity = used() + 16;
    assert(save_lf(0, 1, 96, 0, next) == FDS_ERR_NO_SPACE_IN_FLASH);
    profile_list_info_t info; assert(profile_list_info(0, TAG_SENSE_LF, &info) && info.count == 3);
}

static void test_final_page_retry(void) {
    reset(); uint8_t cards[96 * 22]; lf_cards(cards, 96, 63);
    assert(profile_list_page(0, TAG_SENSE_LF, 0, 96, 65, 0, 32, cards) == NRF_SUCCESS);
    size_t first = used();
    assert(profile_list_page(0, TAG_SENSE_LF, 0, 96, 65, 0, 32, cards) == NRF_SUCCESS && used() == first);
    assert(profile_list_page(0, TAG_SENSE_LF, 0, 96, 65, 32, 32, cards + 32 * 22) == NRF_SUCCESS);
    writes = 0; fail_after = 1;
    assert(profile_list_page(0, TAG_SENSE_LF, 0, 96, 65, 64, 32, cards + 64 * 22) == FDS_ERR_NO_SPACE_IN_FLASH);
    fail_after = -1;
    assert(profile_list_page(0, TAG_SENSE_LF, 0, 96, 65, 64, 32, cards + 64 * 22) == NRF_SUCCESS);
    size_t committed = used();
    assert(profile_list_page(0, TAG_SENSE_LF, 0, 96, 65, 64, 32, cards + 64 * 22) == NRF_SUCCESS && used() == committed);
}

static void test_unchanged_pages_are_reused(void) {
    reset();
    uint8_t cards[300 * 22]; lf_cards(cards, 300, 95);
    assert(save_lf(0, 0, 300, 299, cards) == NRF_SUCCESS);
    size_t baseline = used();
    capacity = baseline + 716 + 44;
    cards[256 * 22 + 2] ^= 1;
    assert(save_lf(0, 1, 300, 299, cards) == NRF_SUCCESS);
    assert(used() == baseline);
    uint8_t entry[22]; assert(profile_lf_entry(0, 256, entry));
    assert(!memcmp(entry, cards + 256 * 22, 22));
}

static void test_discard_reclaims_uncommitted_data(void) {
    reset();
    uint8_t cards[64 * 22]; lf_cards(cards, 64, 111);
    assert(save_lf(0, 0, 1, 0, cards) == NRF_SUCCESS);
    size_t baseline = used();
    assert(profile_list_page(0, TAG_SENSE_LF, 1, 64, 0, 0, 32, cards) == NRF_SUCCESS);
    assert(used() > baseline);
    profile_discard_staging(0, TAG_SENSE_LF);
    assert(used() == baseline);
    profile_list_info_t info; assert(profile_list_info(0, TAG_SENSE_LF, &info) && info.count == 1);
}

static void test_hf_upload_and_atomic_index(void) {
    reset();
    hf_compact_card_t card = {0}; card.type = 1001; card.uid_size = 4; card.uid[0] = 4;
    card.payload_size = hf_compact_memory_size(card.type); assert(hf_compact_defaults(card.type, card.payload, sizeof(card.payload)));
    uint8_t encoded[HF_COMPACT_MAX_RECORD]; size_t length = hf_compact_encode(&card, encoded, sizeof(encoded)); assert(length);
    uint16_t key = 0;
    assert(profile_hf_upload(0, &key, length, 0, 16, encoded) == NRF_SUCCESS && key >= 16);
    assert(!fds_is_exists(0x1100, key));
    assert(profile_hf_upload(0, &key, length, 16, length - 16, encoded + 16) == NRF_SUCCESS);
    assert(profile_hf_upload(0, &key, length, 16, length - 16, encoded + 16) == NRF_SUCCESS);
    uint8_t index[] = {key >> 8, key};
    assert(profile_list_page(0, TAG_SENSE_HF, 0, 1, 0, 0, 1, index) == NRF_SUCCESS);
    uint8_t summary[22]; assert(profile_hf_summary(0, key, summary)); assert(summary[4] == 4 && summary[5] == 4);
    uint16_t resolved; assert(profile_resolve(0, TAG_SENSE_HF, TAG_TYPE_UNDEFINED, &resolved) == 1001 && resolved == key);
    profile_store_cleanup(); assert(profile_hf_summary(0, key, summary));
    // The other frequency's snapshot is independent.
    uint8_t lf[22]; lf_cards(lf, 1, 79); assert(save_lf(0, 0, 1, 0, lf) == NRF_SUCCESS);
    assert(profile_hf_summary(0, key, summary));
    assert(profile_list_page(0, TAG_SENSE_HF, 1, 0, 0, 0, 0, index) == NRF_SUCCESS);
    assert(!fds_is_exists(0x1100, key));
    uint8_t entry[22]; assert(profile_lf_entry(0, 0, entry));
}

static void test_legacy_reclamation_and_deleted_transaction(void) {
    reset();
    uint32_t legacy = 0;
    assert(fds_write_sync_result(0x1100, 1, 4, &legacy) == NRF_SUCCESS);
    uint8_t cards[64 * 22]; lf_cards(cards, 64, 127);
    writes = 0; fail_after = 1;
    assert(save_lf(0, 0, 1, 0, cards) == FDS_ERR_NO_SPACE_IN_FLASH);
    assert(fds_is_exists(0x1100, 1));
    fail_after = -1; profile_store_cleanup();
    assert(fds_is_exists(0x1100, 1));
    assert(save_lf(0, 0, 1, 0, cards) == NRF_SUCCESS);
    assert(!fds_is_exists(0x1100, 1));

    assert(fds_write_sync_result(0x1100, 2, 4, &legacy) == NRF_SUCCESS);
    uint8_t index[] = {0, 2};
    assert(profile_list_page(0, TAG_SENSE_HF, 0, 1, 0, 0, 1, index) == NRF_SUCCESS);
    profile_store_cleanup(); assert(fds_is_exists(0x1100, 2));
    assert(profile_list_page(0, TAG_SENSE_HF, 1, 0, 0, 0, 0, index) == NRF_SUCCESS);
    assert(!fds_is_exists(0x1100, 2));

    profile_list_forget(0, TAG_SENSE_LF);
    assert(profile_list_page(0, TAG_SENSE_LF, 0, 64, 0, 0, 32, cards) == NRF_SUCCESS);
    profile_list_forget(0, TAG_SENSE_LF);
    assert(profile_list_page(0, TAG_SENSE_LF, 0, 64, 0, 32, 32, cards + 32 * 22) == NRF_ERROR_INVALID_STATE);
    assert(save_lf(0, 0, 64, 0, cards) == NRF_SUCCESS);
}

int main(void) {
    test_large_lf_and_selection(); test_power_loss_and_full_flash(); test_final_page_retry(); test_hf_upload_and_atomic_index();
    test_unchanged_pages_are_reused(); test_discard_reclaims_uncommitted_data();
    test_legacy_reclamation_and_deleted_transaction();
    reset(); puts("Manual profile persistence, capacity and failure checks passed"); return 0;
}
