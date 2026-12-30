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
ret_code_t hf_storage_write_profile(uint8_t slot, uint16_t key, const uint8_t *data, uint16_t length) {
    hf_compact_card_t card;
    if (!hf_compact_decode(data, length, &card)) return NRF_ERROR_INVALID_DATA;
    return fds_write_sync_result(0x1100 + slot, key, length, (void *)data);
}
ret_code_t hf_storage_write_card(uint16_t file, uint16_t key, tag_specific_type_t type,
    uint16_t length, const uint8_t *data) {
    assert(type == TAG_TYPE_MIFARE_1024);
    return fds_write_sync_result(file, key, length, (void *)data);
}
uint16_t lf_tag_id_size(tag_specific_type_t type) {
    if (type == TAG_TYPE_EM410X) return 5;
    if (type == TAG_TYPE_EM410X_ELECTRA || type == TAG_TYPE_HID_PROX) return 13;
    return 0;
}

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

static bool background_pending;
static fds_record_desc_t pending_record;

bool fds_delete_background_pending(void) {
    return background_pending;
}

ret_code_t fds_delete_background(fds_record_desc_t *desc) {
    assert(!background_pending);
    pending_record = *desc;
    background_pending = true;
    return NRF_SUCCESS;
}

static void test_startup_cleanup(void) {
    reset();
    uint32_t data = 0;
    assert(fds_write_sync_result(0x1100, 2, sizeof(data), &data) == NRF_SUCCESS);
    assert(fds_write_sync_result(0x1100, 0x10, sizeof(data), &data) == NRF_SUCCESS);
    assert(profile_store_cleanup_step() && background_pending);
    assert(records[pending_record.index].header.record_key == 0x10);
    // A missing completion event must never block the caller or queue duplicates.
    for (unsigned i = 0; i < 100; i++) assert(profile_store_cleanup_step());
    assert(fds_is_exists(0x1100, 0x10));
    assert(fds_delete_sync(0x1100, 0x10) == 1);
    background_pending = false;
    for (unsigned i = 0; i < 15; i++) assert(profile_store_cleanup_step());
    assert(!profile_store_cleanup_step());
    assert(!background_pending && fds_is_exists(0x1100, 2));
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
    assert(used() == 28);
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
    capacity = baseline + 716 + 48;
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

static void test_modes_v1_compat_and_odd_hf_shrink(void) {
    reset();
    uint8_t cards[3 * 22]; lf_cards(cards, 3, 21);
    assert(save_lf(1, 0, 3, 0, cards) == NRF_SUCCESS);
    profile_list_info_t info;
    assert(profile_list_info(1, TAG_SENSE_LF, &info));
    assert(info.mode == PROFILE_MODE_PER_FIELD && info.timing_primary == PROFILE_LF_BURSTS_DEFAULT && info.timing_silence == PROFILE_LF_SILENCE_DEFAULT);

    // Invalid mode/timing rejected
    assert(profile_list_set_mode(1, TAG_SENSE_LF, info.revision, 3, 1, 0) == NRF_ERROR_INVALID_PARAM);
    assert(profile_list_set_mode(1, TAG_SENSE_LF, info.revision, PROFILE_MODE_WHILE_PRESENT, 0, 0) == NRF_ERROR_INVALID_PARAM);
    assert(profile_list_set_mode(1, TAG_SENSE_LF, info.revision, PROFILE_MODE_WHILE_PRESENT, 11, 0) == NRF_ERROR_INVALID_PARAM);
    assert(profile_list_set_mode(1, TAG_SENSE_LF, info.revision, PROFILE_MODE_WHILE_PRESENT, 2, 31) == NRF_ERROR_INVALID_PARAM);
    // Stale revision rejected
    assert(profile_list_set_mode(1, TAG_SENSE_LF, 0, PROFILE_MODE_MANUAL, 1, 0) == NRF_ERROR_INVALID_STATE);
    // Valid update persists across subsequent list page saves
    assert(profile_list_set_mode(1, TAG_SENSE_LF, info.revision, PROFILE_MODE_WHILE_PRESENT, 4, 15) == NRF_SUCCESS);
    assert(profile_list_info(1, TAG_SENSE_LF, &info));
    assert(info.mode == PROFILE_MODE_WHILE_PRESENT && info.timing_primary == 4 && info.timing_silence == 15 && info.revision == 2);
    assert(save_lf(1, info.revision, 2, 1, cards) == NRF_SUCCESS);
    assert(profile_list_info(1, TAG_SENSE_LF, &info));
    assert(info.mode == PROFILE_MODE_WHILE_PRESENT && info.timing_primary == 4 && info.timing_silence == 15 && info.count == 2);

    // Runtime pos retention
    profile_runtime_pos_set(TAG_SENSE_LF, 1, 1);
    assert(profile_runtime_pos_get(TAG_SENSE_LF, 1, 2, 0) == 1);
    assert(profile_runtime_pos_get(TAG_SENSE_LF, 2, 2, 0) == 0);
    profile_runtime_pos_clear(TAG_SENSE_LF);
    assert(profile_runtime_pos_get(TAG_SENSE_LF, 1, 2, 1) == 1);

    // v1 root (12-byte header, reserved byte 3 = 0) reads as Each tap with defaults
    uint8_t v1_root[12] = { 'P', 1, TAG_SENSE_HF, 0, 0, 0, 0, 0, 0, 0, 0, 7 };
    assert(fds_write_sync_result(0x1102, 3, sizeof(v1_root), v1_root) == NRF_SUCCESS);
    assert(profile_list_info(2, TAG_SENSE_HF, &info));
    assert(info.revision == 7 && info.mode == PROFILE_MODE_PER_FIELD && info.timing_primary == PROFILE_HF_DWELL_DEFAULT && info.timing_silence == PROFILE_HF_SILENCE_DEFAULT);

    // Shrinking a 2-card HF page (4 B) to 1-card (2 B + 2 pad) must not falsely match old page
    hf_compact_card_t card = {0}; card.type = 1001; card.uid_size = 4; card.uid[0] = 0xAA;
    card.payload_size = hf_compact_memory_size(card.type); assert(hf_compact_defaults(card.type, card.payload, sizeof(card.payload)));
    uint8_t encoded[HF_COMPACT_MAX_RECORD]; size_t length = hf_compact_encode(&card, encoded, sizeof(encoded)); assert(length);
    uint16_t k1 = 0, k2 = 0;
    assert(profile_hf_upload(3, &k1, length, 0, length, encoded) == NRF_SUCCESS);
    card.uid[0] = 0xBB;
    length = hf_compact_encode(&card, encoded, sizeof(encoded)); assert(length);
    assert(profile_hf_upload(3, &k2, length, 0, length, encoded) == NRF_SUCCESS);
    uint8_t two[4] = { (uint8_t)(k1 >> 8), (uint8_t)k1, (uint8_t)(k2 >> 8), (uint8_t)k2 };
    assert(profile_list_page(3, TAG_SENSE_HF, 0, 2, 0, 0, 2, two) == NRF_SUCCESS);
    uint8_t one[2] = { (uint8_t)(k1 >> 8), (uint8_t)k1 };
    assert(profile_list_page(3, TAG_SENSE_HF, 1, 1, 0, 0, 1, one) == NRF_SUCCESS);
    assert(fds_is_exists(0x1103, k1) && !fds_is_exists(0x1103, k2));
    uint16_t got_key = 0;
    assert(profile_hf_key(3, 0, &got_key) && got_key == k1);
    assert(!profile_hf_key(3, 1, &got_key));
}

static void test_v3_root_and_metadata_pages(void) {
    reset();
    uint8_t cards[40 * 22]; lf_cards(cards, 40, 55);
    assert(save_lf(4, 0, 40, 1, cards) == NRF_SUCCESS);
    profile_list_info_t info;
    assert(profile_list_info(4, TAG_SENSE_LF, &info) && info.revision == 1 && info.count == 40);

    // Build two packed metadata pages: page 0 = 32 entries, page 1 = 8 entries
    uint8_t page0[PROFILE_META_PAGE_MAX], page1[PROFILE_META_PAGE_MAX];
    uint16_t len0 = 0, len1 = 0;
    for (unsigned i = 0; i < 40; i++) {
        uint8_t *dst = i < 32 ? page0 : page1;
        uint16_t *len = i < 32 ? &len0 : &len1;
        dst[(*len)++] = 1; // has GUID
        for (unsigned b = 0; b < 16; b++) dst[(*len)++] = (uint8_t)(i + b);
        char name[16];
        int nlen = snprintf(name, sizeof(name), "Card-%02u", i);
        dst[(*len)++] = (uint8_t)nlen;
        memcpy(dst + *len, name, (size_t)nlen);
        *len += (uint16_t)nlen;
    }

    // Reject invalid packed metadata and stale revision
    uint8_t bad[2] = { 2, 0 };
    assert(profile_meta_page_write(4, TAG_SENSE_LF, 1, 40, 0, 1, bad, sizeof(bad)) == NRF_ERROR_INVALID_PARAM);
    assert(profile_meta_page_write(4, TAG_SENSE_LF, 99, 40, 0, 32, page0, len0) == NRF_ERROR_INVALID_STATE);

    // Write both pages atomically -> upgrades root to v3, rev 2
    assert(profile_meta_page_write(4, TAG_SENSE_LF, 1, 40, 0, 32, page0, len0) == NRF_SUCCESS);
    assert(profile_meta_page_write(4, TAG_SENSE_LF, 1, 40, 32, 8, page1, len1) == NRF_SUCCESS);
    assert(profile_list_info(4, TAG_SENSE_LF, &info) && info.revision == 2);

    // Select & mode changes preserve v3 root and metadata pages
    assert(profile_list_select(4, TAG_SENSE_LF, 2, 35) == NRF_SUCCESS);
    assert(profile_list_set_mode(4, TAG_SENSE_LF, 3, PROFILE_MODE_WHILE_PRESENT, 3, 5) == NRF_SUCCESS);
    profile_store_cleanup();

    // Read back page 0 and page 1
    uint8_t read_buf[PROFILE_META_PAGE_MAX];
    uint16_t read_len = 0; uint8_t returned = 0;
    assert(profile_meta_page_read(4, TAG_SENSE_LF, 0, 32, read_buf, sizeof(read_buf), &read_len, &returned, &info));
    assert(returned == 32 && read_len == len0 && !memcmp(read_buf, page0, len0) && info.revision == 4);
    assert(profile_meta_page_read(4, TAG_SENSE_LF, 32, 32, read_buf, sizeof(read_buf), &read_len, &returned, &info));
    assert(returned == 8 && read_len == len1 && !memcmp(read_buf, page1, len1));

    // Rewrite with unchanged page 0 and modified page 1 -> page 0 reused, old page 1 reclaimed
    size_t before = used();
    page1[1] ^= 0xFF;
    assert(profile_meta_page_write(4, TAG_SENSE_LF, 4, 40, 0, 32, page0, len0) == NRF_SUCCESS);
    assert(profile_meta_page_write(4, TAG_SENSE_LF, 4, 40, 32, 8, page1, len1) == NRF_SUCCESS);
    assert(used() == before);
    assert(profile_meta_page_read(4, TAG_SENSE_LF, 32, 32, read_buf, sizeof(read_buf), &read_len, &returned, &info));
    assert(returned == 8 && read_len == len1 && !memcmp(read_buf, page1, len1));
}

static void test_append_profiles(void) {
    reset();
    uint8_t legacy[LF_CYCLE_SIZE] = {1, 2, 3, 4, 5};
    legacy[LF_CYCLE_MARKER] = 0xC7;
    legacy[LF_CYCLE_VERSION] = 6;
    legacy[LF_CYCLE_COUNT] = 2;
    lf_cycle_store_settings(legacy, (lf_cycle_settings_t){LF_CYCLE_MODE_WHILE_PRESENT, 3, 4});
    legacy[LF_CYCLE_EXTRAS + 1] = 200;
    legacy[LF_CYCLE_EXTRAS + 2] = 9;
    lf_cycle_store_freq(legacy, 1, 134000);
    assert(fds_write_sync_result(0x1100, 1, sizeof(legacy), legacy) == NRF_SUCCESS);
    uint8_t nick[] = {3, 'O', 'l', 'd'};
    assert(fds_write_sync_result(0x1200, 1, sizeof(nick), nick) == NRF_SUCCESS);
    uint8_t id[13] = {0x12, 0x34, 0x56, 0x78, 0x90, 0xFF, 0x84, 0xA6, 0x4A, 0x98, 0xF8, 0xC8, 0x02};
    assert(profile_append_lf(0, TAG_TYPE_EM410X, TAG_TYPE_EM410X_ELECTRA, id) == NRF_SUCCESS);
    profile_list_info_t info;
    assert(profile_list_info(0, TAG_SENSE_LF, &info) && info.count == 3 && info.selected == 2);
    assert(info.mode == PROFILE_MODE_WHILE_PRESENT && info.timing_primary == 3 && info.timing_silence == 4);
    uint8_t entry[PROFILE_LF_ENTRY_SIZE];
    assert(profile_lf_entry(0, 0, entry) && !memcmp(entry + 2, legacy, 5));
    assert(profile_lf_entry(0, 1, entry) && entry[2] == 9 && entry[20] == 0x0B && entry[21] == 0x70);
    assert(profile_lf_entry(0, 2, entry) && entry[1] == TAG_TYPE_EM410X_ELECTRA);
    assert(!memcmp(entry + 2, id, sizeof(id)));
    uint16_t active_key;
    assert(profile_resolve(0, TAG_SENSE_LF, TAG_TYPE_EM410X, &active_key) == TAG_TYPE_EM410X_ELECTRA);
    for (unsigned i = 3; i < 34; i++) {
        id[0] = i;
        assert(profile_append_lf(0, 100, 100, id) == NRF_SUCCESS);
    }
    assert(profile_list_info(0, TAG_SENSE_LF, &info) && info.count == 34 && info.selected == 33);
    assert(profile_runtime_pos_get(TAG_SENSE_LF, 0, 34, 0) == 33);
    uint8_t meta[PROFILE_META_PAGE_MAX], returned;
    uint16_t length;
    assert(profile_meta_page_read(0, TAG_SENSE_LF, 0, 32, meta, sizeof(meta), &length, &returned, NULL));
    assert(returned == 32 && !memcmp(meta + 1, nick, sizeof(nick)));
    assert(profile_meta_page_read(0, TAG_SENSE_LF, 32, 32, meta, sizeof(meta), &length, &returned, NULL));
    assert(returned == 2 && length == 16 && !memcmp(meta + 2, "Cloned", 6));

    // A failed page or root write must leave the previous selection and metadata readable.
    size_t previous = used();
    for (int fail = 0; fail < 3; fail++) {
        fail_after = fail;
        writes = 0;
        assert(profile_append_lf(0, 100, 200, id) == FDS_ERR_NO_SPACE_IN_FLASH);
        assert(profile_list_info(0, TAG_SENSE_LF, &info) && info.count == 34 && info.selected == 33);
        assert(profile_lf_entry(0, 33, entry) && entry[2] == 33 && used() == previous);
    }
    fail_after = -1;
    uint8_t hf[16] = {200, 1, 3, 233, 0, 4};
    assert(fds_write_sync_result(0x1100, 2, sizeof(hf), hf) == NRF_SUCCESS);
    hf[9] = 7;
    assert(profile_append_hf(0, 1001, 1001, sizeof(hf), hf) == NRF_SUCCESS);
    assert(profile_list_info(0, TAG_SENSE_HF, &info) && info.count == 2 && info.selected == 1);
    uint16_t key;
    assert(profile_hf_key(0, 0, &key) && key == 2);
    assert(profile_hf_key(0, 1, &key) && key >= 16);
    uint8_t summary[22];
    assert(profile_hf_summary(0, 2, summary) && summary[5] == 0);
    assert(profile_hf_summary(0, key, summary) && summary[5] == 7);
    assert(profile_lf_entry(0, 33, entry) && entry[2] == 33);
}

int main(void) {
    test_startup_cleanup();
    test_append_profiles();
    test_large_lf_and_selection(); test_power_loss_and_full_flash(); test_final_page_retry(); test_hf_upload_and_atomic_index();
    test_unchanged_pages_are_reused(); test_discard_reclaims_uncommitted_data();
    test_legacy_reclamation_and_deleted_transaction(); test_modes_v1_compat_and_odd_hf_shrink();
    test_v3_root_and_metadata_pages();
    reset(); puts("Profile persistence, mode, metadata, capacity and failure checks passed"); return 0;
}
