#include "profile_store.h"
#include "fds_ids.h"
#include "hf_compact_record.h"
#include "hf_compact_storage.h"
#include "lf_cycle_record.h"
#include "bsp_wdt.h"
#include <stddef.h>
#include <string.h>

#define ROOT_HEADER_V1 12
#define ROOT_HEADER_V2 16
#define ROOT_FLAG_META 0x01u
#define ROOT_CAPACITY 8172
#define SLOT_FILE(slot) (0x1100u + (slot))

#if defined(NRF52840_XXAA) || defined(NRF52833_XXAA) || defined(NRF52)
#define PROFILE_NOINIT __attribute__((section(".noinit")))
#else
#define PROFILE_NOINIT
#endif

#define CYCLE_RETENTION_MAGIC 0x4359434Cu

typedef struct {
    uint32_t magic;
    uint8_t hf_slot;
    uint8_t lf_slot;
    uint16_t hf_index;
    uint16_t lf_index;
    uint16_t checksum;
} cycle_retention_t;

static cycle_retention_t m_cycle_retention PROFILE_NOINIT;

static uint8_t m_root[ROOT_CAPACITY] __attribute__((aligned(4)));
static uint8_t m_upload[HF_COMPACT_MAX_RECORD] __attribute__((aligned(4)));
static uint8_t m_meta_page[PROFILE_META_PAGE_MAX] __attribute__((aligned(4)));
static uint8_t m_references[2048];
static uint32_t m_active_color[8][2];
static volatile bool m_active_color_valid[8][2];
static bool m_keep_legacy;
static struct {
    bool active, complete;
    uint8_t slot;
    tag_sense_type_t sense;
    uint16_t total, selected, received;
    uint32_t revision;
} m_transaction;
static struct {
    bool active, complete;
    uint8_t slot;
    tag_sense_type_t sense;
    uint16_t total, received;
    uint32_t revision;
} m_meta_tx;
static struct {
    bool active, complete;
    uint8_t slot;
    uint16_t key, total, received;
} m_upload_state;

static uint16_t be16(const uint8_t *p) { return (uint16_t)p[0] << 8 | p[1]; }
static uint32_t be32(const uint8_t *p) { return (uint32_t)be16(p) << 16 | be16(p + 2); }
static void put16(uint8_t *p, uint16_t n) { p[0] = n >> 8; p[1] = n; }
static void put32(uint8_t *p, uint32_t n) { put16(p, n >> 16); put16(p + 2, n); }
static uint16_t root_key(tag_sense_type_t sense) { return sense == TAG_SENSE_HF ? 3 : 4; }
static unsigned page_count(unsigned cards) { return (cards + PROFILE_PAGE_CARDS - 1) / PROFILE_PAGE_CARDS; }
static uint16_t first_key(tag_sense_type_t sense) { return sense == TAG_SENSE_HF ? 0x10 : 0x4000; }
static uint16_t end_key(tag_sense_type_t sense) { return sense == TAG_SENSE_HF ? 0x4000 : 0x8000; }

static uint16_t retention_checksum(const cycle_retention_t *r) {
    const uint8_t *bytes = (const uint8_t *)r;
    uint16_t sum = 0x5A3Cu;
    for (size_t i = 0; i < offsetof(cycle_retention_t, checksum); i++) {
        sum = (uint16_t)((sum << 5) ^ (sum >> 11) ^ bytes[i]);
    }
    return sum;
}

static bool retention_valid(void) {
    return m_cycle_retention.magic == CYCLE_RETENTION_MAGIC &&
        m_cycle_retention.checksum == retention_checksum(&m_cycle_retention);
}

static void retention_init_if_needed(void) {
    if (!retention_valid()) {
        m_cycle_retention.magic = CYCLE_RETENTION_MAGIC;
        m_cycle_retention.hf_slot = 0xFF;
        m_cycle_retention.lf_slot = 0xFF;
        m_cycle_retention.hf_index = 0;
        m_cycle_retention.lf_index = 0;
        m_cycle_retention.checksum = retention_checksum(&m_cycle_retention);
    }
}

uint16_t profile_runtime_pos_get(tag_sense_type_t sense, uint8_t slot, uint16_t count, uint16_t fallback) {
    if (!count) return 0;
    if (fallback >= count) fallback = 0;
    if (!retention_valid()) return fallback;
    if (sense == TAG_SENSE_HF) {
        if (m_cycle_retention.hf_slot == slot && m_cycle_retention.hf_index < count) {
            return m_cycle_retention.hf_index;
        }
    } else if (sense == TAG_SENSE_LF) {
        if (m_cycle_retention.lf_slot == slot && m_cycle_retention.lf_index < count) {
            return m_cycle_retention.lf_index;
        }
    }
    return fallback;
}

static void invalidate_active_color(tag_sense_type_t sense, uint8_t slot) {
    unsigned s = sense == TAG_SENSE_HF ? 0 : 1;
    if (slot < 8) {
        m_active_color_valid[slot][s] = false;
    } else {
        for (unsigned i = 0; i < 8; i++) m_active_color_valid[i][s] = false;
    }
}

void profile_runtime_pos_set(tag_sense_type_t sense, uint8_t slot, uint16_t index) {
    retention_init_if_needed();
    if (sense == TAG_SENSE_HF) {
        m_cycle_retention.hf_slot = slot;
        m_cycle_retention.hf_index = index;
    } else if (sense == TAG_SENSE_LF) {
        m_cycle_retention.lf_slot = slot;
        m_cycle_retention.lf_index = index;
    }
    m_cycle_retention.checksum = retention_checksum(&m_cycle_retention);
    invalidate_active_color(sense, slot);
}

void profile_runtime_pos_clear(tag_sense_type_t sense) {
    retention_init_if_needed();
    if (sense == TAG_SENSE_HF) {
        m_cycle_retention.hf_slot = 0xFF;
        m_cycle_retention.hf_index = 0;
    } else if (sense == TAG_SENSE_LF) {
        m_cycle_retention.lf_slot = 0xFF;
        m_cycle_retention.lf_index = 0;
    }
    m_cycle_retention.checksum = retention_checksum(&m_cycle_retention);
    invalidate_active_color(sense, 0xFF);
}

void profile_default_timing(tag_sense_type_t sense, uint8_t *timing_primary, uint8_t *timing_silence) {
    if (sense == TAG_SENSE_HF) {
        *timing_primary = PROFILE_HF_DWELL_DEFAULT;
        *timing_silence = PROFILE_HF_SILENCE_DEFAULT;
    } else {
        *timing_primary = PROFILE_LF_BURSTS_DEFAULT;
        *timing_silence = PROFILE_LF_SILENCE_DEFAULT;
    }
}

bool profile_mode_valid(tag_sense_type_t sense, uint8_t mode, uint8_t timing_primary, uint8_t timing_silence) {
    if (mode > PROFILE_MODE_MANUAL || timing_silence > PROFILE_SILENCE_MAX) return false;
    if (sense == TAG_SENSE_HF) {
        return timing_primary >= PROFILE_HF_DWELL_MIN && timing_primary <= PROFILE_HF_DWELL_MAX;
    }
    if (sense == TAG_SENSE_LF) {
        return timing_primary >= 1 && timing_primary <= PROFILE_LF_BURSTS_MAX;
    }
    return false;
}

static bool open_record(uint8_t slot, uint16_t key, fds_record_desc_t *desc, fds_flash_record_t *record) {
    fds_find_token_t token = {0};
    return slot < 8 && fds_record_find(SLOT_FILE(slot), key, desc, &token) == NRF_SUCCESS &&
        fds_record_open(desc, record) == NRF_SUCCESS;
}

static bool parse_root_header(const uint8_t *data, size_t size, tag_sense_type_t sense,
    profile_list_info_t *info, unsigned *pages_offset, bool *has_meta_out) {
    if (size < ROOT_HEADER_V1 || data[0] != 0x50 || data[2] != sense) return false;
    uint8_t version = data[1];
    unsigned header_size;
    bool has_meta = false;
    if (version == 1) {
        if (data[3] != 0) return false;
        header_size = ROOT_HEADER_V1;
        info->mode = PROFILE_MODE_PER_FIELD;
        profile_default_timing(sense, &info->timing_primary, &info->timing_silence);
    } else if (version == 2) {
        if (size < ROOT_HEADER_V2 || data[14] != 0 || data[15] != 0) return false;
        header_size = ROOT_HEADER_V2;
        info->mode = data[3];
        info->timing_primary = data[12];
        info->timing_silence = data[13];
        if (!profile_mode_valid(sense, info->mode, info->timing_primary, info->timing_silence)) return false;
    } else if (version == 3) {
        if (size < ROOT_HEADER_V2 || (data[14] & ~ROOT_FLAG_META) != 0 || data[15] != 0) return false;
        header_size = ROOT_HEADER_V2;
        has_meta = (data[14] & ROOT_FLAG_META) != 0;
        info->mode = data[3];
        info->timing_primary = data[12];
        info->timing_silence = data[13];
        if (!profile_mode_valid(sense, info->mode, info->timing_primary, info->timing_silence)) return false;
    } else {
        return false;
    }
    info->count = be16(data + 4);
    info->selected = be16(data + 6);
    info->revision = be32(data + 8);
    size_t pages = page_count(info->count);
    size_t needed = header_size + pages * (has_meta ? 4u : 2u);
    if (needed > size || size - needed > 3) return false;
    if (info->count ? info->selected >= info->count : info->selected != 0) return false;
    if (pages_offset) *pages_offset = header_size;
    if (has_meta_out) *has_meta_out = has_meta;
    return true;
}

bool profile_list_info(uint8_t slot, tag_sense_type_t sense, profile_list_info_t *info) {
    fds_record_desc_t desc;
    fds_flash_record_t record;
    if (!open_record(slot, root_key(sense), &desc, &record)) return false;
    bool valid = parse_root_header(record.p_data, (size_t)record.p_header->length_words * 4, sense, info, NULL, NULL);
    return fds_record_close(&desc) == NRF_SUCCESS && valid;
}

static bool get_page_key(uint8_t slot, tag_sense_type_t sense, uint16_t index, uint16_t *key) {
    fds_record_desc_t desc;
    fds_flash_record_t record;
    if (!open_record(slot, root_key(sense), &desc, &record)) return false;
    profile_list_info_t info;
    unsigned pages_offset = 0;
    bool valid = parse_root_header(record.p_data, (size_t)record.p_header->length_words * 4, sense, &info, &pages_offset, NULL) &&
        index < info.count;
    if (valid) {
        *key = be16((const uint8_t *)record.p_data + pages_offset + (index / PROFILE_PAGE_CARDS) * 2);
        valid = *key >= first_key(sense) && *key < end_key(sense);
    }
    return fds_record_close(&desc) == NRF_SUCCESS && valid;
}

static bool get_meta_page_key(uint8_t slot, tag_sense_type_t sense, unsigned page_index, uint16_t *key) {
    *key = 0;
    fds_record_desc_t desc;
    fds_flash_record_t record;
    if (!open_record(slot, root_key(sense), &desc, &record)) return false;
    profile_list_info_t info;
    unsigned pages_offset = 0;
    bool has_meta = false;
    bool valid = parse_root_header(record.p_data, (size_t)record.p_header->length_words * 4, sense, &info, &pages_offset, &has_meta);
    unsigned pages = page_count(info.count);
    if (valid && has_meta && page_index < pages) {
        *key = be16((const uint8_t *)record.p_data + pages_offset + pages * 2 + page_index * 2);
        if (*key != 0 && (*key < first_key(sense) || *key >= end_key(sense))) *key = 0;
    }
    return fds_record_close(&desc) == NRF_SUCCESS && valid;
}

static bool get_entry(uint8_t slot, tag_sense_type_t sense, uint16_t index, uint8_t *entry) {
    uint16_t key;
    if (!get_page_key(slot, sense, index, &key)) return false;
    fds_record_desc_t desc;
    fds_flash_record_t record;
    if (!open_record(slot, key, &desc, &record)) return false;
    unsigned entry_size = sense == TAG_SENSE_HF ? 2 : PROFILE_LF_ENTRY_SIZE;
    unsigned offset = (index % PROFILE_PAGE_CARDS) * entry_size;
    bool valid = offset + entry_size <= (unsigned)record.p_header->length_words * 4;
    if (valid) memcpy(entry, (const uint8_t *)record.p_data + offset, entry_size);
    return fds_record_close(&desc) == NRF_SUCCESS && valid;
}

bool profile_hf_key(uint8_t slot, uint16_t index, uint16_t *key) {
    uint8_t entry[2];
    if (!get_entry(slot, TAG_SENSE_HF, index, entry)) return false;
    *key = be16(entry);
    return *key == 2 || (*key >= 0x10 && *key < 0x4000);
}

bool profile_lf_entry(uint8_t slot, uint16_t index, uint8_t entry[PROFILE_LF_ENTRY_SIZE]) {
    return get_entry(slot, TAG_SENSE_LF, index, entry);
}

tag_specific_type_t profile_resolve_index(uint8_t slot, tag_sense_type_t sense, uint16_t index,
    tag_specific_type_t fallback, uint16_t *key) {
    *key = sense;
    profile_list_info_t info;
    if (!profile_list_info(slot, sense, &info)) {
        return fds_is_exists(SLOT_FILE(slot), root_key(sense)) ? TAG_TYPE_UNDEFINED : fallback;
    }
    if (!info.count || index >= info.count) return TAG_TYPE_UNDEFINED;
    if (sense == TAG_SENSE_LF) {
        uint8_t entry[PROFILE_LF_ENTRY_SIZE];
        return profile_lf_entry(slot, index, entry) ? (tag_specific_type_t)be16(entry) : TAG_TYPE_UNDEFINED;
    }
    if (!profile_hf_key(slot, index, key)) return TAG_TYPE_UNDEFINED;
    fds_record_desc_t desc;
    fds_flash_record_t record;
    if (!open_record(slot, *key, &desc, &record)) return TAG_TYPE_UNDEFINED;
    const uint8_t *data = record.p_data;
    tag_specific_type_t type = fallback;
    if (record.p_header->length_words > 0 && data[0] == 200 && data[1] == 1) type = be16(data + 2);
    if (fds_record_close(&desc) != NRF_SUCCESS) return TAG_TYPE_UNDEFINED;
    return type;
}

tag_specific_type_t profile_resolve(uint8_t slot, tag_sense_type_t sense, tag_specific_type_t fallback, uint16_t *key) {
    profile_list_info_t info;
    if (!profile_list_info(slot, sense, &info)) {
        *key = sense;
        return fds_is_exists(SLOT_FILE(slot), root_key(sense)) ? TAG_TYPE_UNDEFINED : fallback;
    }
    if (!info.count) {
        *key = sense;
        return TAG_TYPE_UNDEFINED;
    }
    uint16_t index = info.selected;
    if (info.mode != PROFILE_MODE_MANUAL && info.count > 1) {
        index = profile_runtime_pos_get(sense, slot, info.count, info.selected);
    }
    return profile_resolve_index(slot, sense, index, fallback, key);
}

static ret_code_t allocate_key(uint8_t slot, tag_sense_type_t sense, uint16_t *key) {
    for (uint16_t candidate = first_key(sense); candidate < end_key(sense); candidate++) {
        if (m_upload_state.active && !m_upload_state.complete && slot == m_upload_state.slot && candidate == m_upload_state.key) continue;
        if (!fds_is_exists(SLOT_FILE(slot), candidate)) { *key = candidate; return NRF_SUCCESS; }
        if ((candidate & 63) == 0) bsp_wdt_feed();
    }
    return FDS_ERR_NO_SPACE_IN_FLASH;
}

bool profile_hf_record(uint8_t slot, uint16_t key, uint16_t *length, uint8_t *data) {
    return (key == 2 || (key >= 0x10 && key < 0x4000)) && fds_read_sync(SLOT_FILE(slot), key, length, data);
}

bool profile_hf_read_part(uint8_t slot, uint16_t key, uint16_t offset, uint16_t length, uint8_t *data, uint16_t *total) {
    if (key != 2 && (key < 0x10 || key >= 0x4000)) return false;
    fds_record_desc_t desc;
    fds_flash_record_t record;
    if (!open_record(slot, key, &desc, &record)) return false;
    *total = record.p_header->length_words * 4;
    const uint8_t *bytes = record.p_data;
    bool valid = *total >= 14 && bytes[0] == 200 && bytes[1] == 1 && offset <= *total && length <= *total - offset;
    if (valid) memcpy(data, bytes + offset, length);
    return fds_record_close(&desc) == NRF_SUCCESS && valid;
}

bool profile_hf_summary(uint8_t slot, uint16_t key, uint8_t summary[22]) {
    uint8_t header[20];
    uint16_t total;
    // A four-byte UID record can be shorter than twenty bytes, so fetch its fixed prefix first.
    if (!profile_hf_read_part(slot, key, 0, 14, header, &total)) return false;
    unsigned uid_size = header[5];
    if (uid_size != 4 && uid_size != 7 && uid_size != 10) return false;
    if (!profile_hf_read_part(slot, key, 0, 10 + uid_size, header, &total)) return false;
    memset(summary, 0, 22);
    put16(summary, key);
    memcpy(summary + 2, header + 2, 2);
    summary[4] = uid_size;
    memcpy(summary + 5, header + 9, uid_size);
    memcpy(summary + 15, header + 6, 2);
    summary[17] = header[8];
    put32(summary + 18, 12 + total);
    return true;
}

static void mark_reference(tag_sense_type_t sense, uint16_t key) {
    if (key < first_key(sense) || key >= end_key(sense)) return;
    unsigned bit = key - first_key(sense);
    m_references[bit / 8] |= 1u << (bit % 8);
}

static bool collect_references(uint8_t slot, tag_sense_type_t sense) {
    memset(m_references, 0, sizeof(m_references));
    m_keep_legacy = true;
    fds_record_desc_t root_desc;
    fds_flash_record_t root;
    if (!open_record(slot, root_key(sense), &root_desc, &root)) return true;
    profile_list_info_t info;
    unsigned pages_offset = 0;
    bool has_meta = false;
    if (!parse_root_header(root.p_data, (size_t)root.p_header->length_words * 4, sense, &info, &pages_offset, &has_meta)) {
        fds_record_close(&root_desc);
        return false;
    }
    m_keep_legacy = false;
    const uint8_t *root_data = root.p_data;
    bool valid = true;
    unsigned pages = page_count(info.count);
    for (unsigned i = 0; valid && i < info.count; i += PROFILE_PAGE_CARDS) {
        uint16_t page = be16(root_data + pages_offset + (i / PROFILE_PAGE_CARDS) * 2);
        if (page < first_key(sense) || page >= end_key(sense)) { valid = false; break; }
        mark_reference(sense, page);
        fds_record_desc_t desc;
        fds_flash_record_t record;
        if (!open_record(slot, page, &desc, &record)) { valid = false; break; }
        unsigned entries = info.count - i;
        if (entries > PROFILE_PAGE_CARDS) entries = PROFILE_PAGE_CARDS;
        const uint8_t *data = record.p_data;
        if ((unsigned)record.p_header->length_words * 4 < entries * (sense == TAG_SENSE_HF ? 2 : PROFILE_LF_ENTRY_SIZE)) valid = false;
        else if (sense == TAG_SENSE_HF) {
            for (unsigned j = 0; j < entries; j++) {
                uint16_t key = be16(data + j * 2);
                if (key == 2) m_keep_legacy = true;
                if (key != 2 && (key < first_key(sense) || key >= end_key(sense))) valid = false;
                mark_reference(sense, key);
            }
        }
        if (fds_record_close(&desc) != NRF_SUCCESS) valid = false;
        bsp_wdt_feed();
    }
    if (valid && has_meta) {
        for (unsigned p = 0; p < pages; p++) {
            uint16_t mkey = be16(root_data + pages_offset + pages * 2 + p * 2);
            if (mkey == 0) continue;
            if (mkey < first_key(sense) || mkey >= end_key(sense)) { valid = false; break; }
            mark_reference(sense, mkey);
        }
    }
    return fds_record_close(&root_desc) == NRF_SUCCESS && valid;
}

static bool find_orphan(uint8_t slot, tag_sense_type_t sense, fds_record_desc_t *desc, uint16_t *key) {
    if (!collect_references(slot, sense)) return false;
    fds_find_token_t token = {0};
    while (fds_record_find_in_file(SLOT_FILE(slot), desc, &token) == NRF_SUCCESS) {
        fds_flash_record_t record;
        if (fds_record_open(desc, &record) != NRF_SUCCESS) return false;
        *key = record.p_header->record_key;
        if (fds_record_close(desc) != NRF_SUCCESS) return false;
        bsp_wdt_feed();
        if (*key == sense && !m_keep_legacy) return true;
        if (*key < first_key(sense) || *key >= end_key(sense)) continue;
        unsigned bit = *key - first_key(sense);
        if (!(m_references[bit / 8] & (1u << (bit % 8)))) return true;
    }
    return false;
}

static void cleanup(uint8_t slot, tag_sense_type_t sense) {
    fds_record_desc_t desc;
    uint16_t key;
    // Rebuild the scan after deletion because the token may point at a deleted record.
    while (find_orphan(slot, sense, &desc, &key)) {
        if (!fds_delete_sync(SLOT_FILE(slot), key)) break;
    }
}

bool profile_store_cleanup_step(void) {
    static uint8_t next;
    if (next >= 16) return false;
    if (m_transaction.active || m_meta_tx.active || m_upload_state.active || fds_delete_background_pending()) {
        return true;
    }

    // Recheck the current root each time. Commands can change it between iterations.
    uint8_t slot = next / 2;
    tag_sense_type_t sense = next % 2 ? TAG_SENSE_LF : TAG_SENSE_HF;
    fds_record_desc_t desc;
    uint16_t key;
    if (!find_orphan(slot, sense, &desc, &key) || fds_delete_background(&desc) != NRF_SUCCESS) {
        next++;
    }
    return next < 16;
}

void profile_store_cleanup(void) {
    m_transaction.active = false;
    m_meta_tx.active = false;
    m_upload_state.active = false;
    for (uint8_t slot = 0; slot < 8; slot++) {
        cleanup(slot, TAG_SENSE_HF);
        cleanup(slot, TAG_SENSE_LF);
    }
}

void profile_discard_staging(uint8_t slot, tag_sense_type_t sense) {
    if (m_transaction.active && m_transaction.slot == slot && m_transaction.sense == sense) m_transaction.active = false;
    if (m_meta_tx.active && m_meta_tx.slot == slot && m_meta_tx.sense == sense) m_meta_tx.active = false;
    if (sense == TAG_SENSE_HF && m_upload_state.active && m_upload_state.slot == slot) m_upload_state.active = false;
    cleanup(slot, sense);
}

void profile_list_forget(uint8_t slot, tag_sense_type_t sense) {
    fds_delete_sync(SLOT_FILE(slot), root_key(sense));
    if (retention_valid() && ((sense == TAG_SENSE_HF && m_cycle_retention.hf_slot == slot) ||
            (sense == TAG_SENSE_LF && m_cycle_retention.lf_slot == slot))) {
        profile_runtime_pos_clear(sense);
    }
    invalidate_active_color(sense, slot);
    profile_discard_staging(slot, sense);
}

static bool valid_lf(const uint8_t *entry) {
    tag_specific_type_t type = be16(entry);
    unsigned id_size = lf_tag_id_size(type);
    if (!id_size || !be32(entry + 18) || !lf_freq_valid(be32(entry + 18))) return false;
    for (unsigned i = id_size; i < 16; i++) if (entry[2 + i]) return false;
    return true;
}

static bool matching_page(uint8_t slot, tag_sense_type_t sense, uint16_t start, unsigned bytes, const uint8_t *entries, uint16_t *key) {
    if (!get_page_key(slot, sense, start, key)) return false;
    fds_record_desc_t desc;
    fds_flash_record_t record;
    if (!open_record(slot, *key, &desc, &record)) return false;
    unsigned padded = (bytes + 3u) & ~3u;
    const uint8_t *stored = (const uint8_t *)record.p_data;
    bool match = (unsigned)record.p_header->length_words * 4 == padded && !memcmp(stored, entries, bytes);
    // Verify trailing word-alignment padding is zero so a 2-card HF page (4 B) cannot match a 1-card page (2 B + 2 pad).
    for (unsigned i = bytes; match && i < padded; i++) {
        if (stored[i] != 0) match = false;
    }
    return fds_record_close(&desc) == NRF_SUCCESS && match;
}

bool profile_storage_bytes(uint8_t slot, tag_sense_type_t sense, uint32_t *bytes) {
    *bytes = 0;
    fds_find_token_t token = {0};
    fds_record_desc_t desc;
    ret_code_t result;
    while ((result = fds_record_find_in_file(SLOT_FILE(slot), &desc, &token)) == NRF_SUCCESS) {
        fds_flash_record_t record;
        if (fds_record_open(&desc, &record) != NRF_SUCCESS) return false;
        uint16_t key = record.p_header->record_key;
        if (key == sense || key == root_key(sense) || (key >= first_key(sense) && key < end_key(sense)))
            *bytes += sizeof(fds_header_t) + (uint32_t)record.p_header->length_words * 4;
        if (fds_record_close(&desc) != NRF_SUCCESS) return false;
    }
    return result == FDS_ERR_NOT_FOUND;
}

ret_code_t profile_hf_upload(uint8_t slot, uint16_t *key, uint16_t total, uint16_t offset,
    uint16_t length, const uint8_t *data) {
    if (slot >= 8 || !total || total > sizeof(m_upload) || offset > total || !length || length > total - offset)
        return NRF_ERROR_INVALID_PARAM;
    if (!*key) {
        if (offset) return NRF_ERROR_INVALID_PARAM;
        ret_code_t result = allocate_key(slot, TAG_SENSE_HF, key);
        if (result != NRF_SUCCESS) return result;
        memset(m_upload, 0, sizeof(m_upload));
        m_upload_state.active = true;
        m_upload_state.complete = false;
        m_upload_state.slot = slot;
        m_upload_state.key = *key;
        m_upload_state.total = total;
        m_upload_state.received = 0;
    }
    if (!m_upload_state.active || slot != m_upload_state.slot || *key != m_upload_state.key || total != m_upload_state.total)
        return NRF_ERROR_INVALID_STATE;
    if (offset < m_upload_state.received) {
        if (length > m_upload_state.received - offset || memcmp(m_upload + offset, data, length)) return NRF_ERROR_INVALID_DATA;
        return NRF_SUCCESS;
    }
    if (offset != m_upload_state.received || m_upload_state.complete) return NRF_ERROR_INVALID_PARAM;
    memcpy(m_upload + offset, data, length);
    m_upload_state.received += length;
    if (m_upload_state.received != total) return NRF_SUCCESS;
    ret_code_t result = hf_storage_write_profile(slot, *key, m_upload, total);
    if (result == NRF_SUCCESS) m_upload_state.complete = true;
    else m_upload_state.received = offset;
    return result;
}

static void write_root_header(uint8_t *buf, uint8_t version, tag_sense_type_t sense, uint8_t mode,
    uint16_t count, uint16_t selected, uint32_t revision, uint8_t timing_primary, uint8_t timing_silence, uint8_t flags) {
    buf[0] = 0x50;
    buf[1] = version;
    buf[2] = sense;
    buf[3] = mode;
    put16(buf + 4, count);
    put16(buf + 6, selected);
    put32(buf + 8, revision);
    buf[12] = timing_primary;
    buf[13] = timing_silence;
    buf[14] = flags;
    buf[15] = 0;
}

static uint16_t meta_entry_skip(const uint8_t *p, uint16_t off) {
    uint8_t fl = p[off++];
    if (fl & PROFILE_META_FLAG_GUID) off += 16u;
    if (fl & PROFILE_META_FLAG_COLOR) off += 3u;
    off += (uint16_t)(1u + p[off]);
    return off;
}

static bool validate_meta_packed(const uint8_t *buf, uint16_t len, uint8_t expected_count, bool allow_pad, uint16_t *exact_len_out) {
    uint16_t off = 0;
    for (unsigned i = 0; i < expected_count; i++) {
        if (off >= len) return false;
        uint8_t flags = buf[off++];
        if ((flags & ~(PROFILE_META_FLAG_GUID | PROFILE_META_FLAG_COLOR)) != 0) return false;
        if (flags & PROFILE_META_FLAG_GUID) {
            if ((unsigned)(len - off) < 16u) return false;
            off += 16u;
        }
        if (flags & PROFILE_META_FLAG_COLOR) {
            if ((unsigned)(len - off) < 3u) return false;
            off += 3u;
        }
        if (off >= len) return false;
        uint8_t name_len = buf[off++];
        if (name_len > PROFILE_META_MAX_NAME || (unsigned)(len - off) < name_len) return false;
        off += name_len;
    }
    if (exact_len_out) *exact_len_out = off;
    if (!allow_pad) return off == len;
    if (len < off || (unsigned)(len - off) > 3u) return false;
    for (uint16_t i = off; i < len; i++) {
        if (buf[i] != 0) return false;
    }
    return true;
}

static bool matching_meta_page(uint8_t slot, tag_sense_type_t sense, unsigned page_index, uint16_t bytes, const uint8_t *packed, uint16_t *key) {
    if (!get_meta_page_key(slot, sense, page_index, key) || *key == 0) return false;
    fds_record_desc_t desc;
    fds_flash_record_t record;
    if (!open_record(slot, *key, &desc, &record)) return false;
    unsigned padded = (bytes + 3u) & ~3u;
    const uint8_t *stored = (const uint8_t *)record.p_data;
    bool match = (unsigned)record.p_header->length_words * 4 == padded && !memcmp(stored, packed, bytes);
    for (unsigned i = bytes; match && i < padded; i++) {
        if (stored[i] != 0) match = false;
    }
    return fds_record_close(&desc) == NRF_SUCCESS && match;
}

ret_code_t profile_list_page(uint8_t slot, tag_sense_type_t sense, uint32_t revision,
    uint16_t total, uint16_t selected, uint16_t start, uint8_t count, const uint8_t *entries) {
    if (slot >= 8 || (sense != TAG_SENSE_HF && sense != TAG_SENSE_LF) ||
        (total ? selected >= total : selected != 0) || start > total || count > PROFILE_PAGE_CARDS ||
        count > total - start || start % PROFILE_PAGE_CARDS ||
        count != (total - start > PROFILE_PAGE_CARDS ? PROFILE_PAGE_CARDS : total - start)) return NRF_ERROR_INVALID_PARAM;
    profile_list_info_t current = {0};
    bool has_current = profile_list_info(slot, sense, &current);
    bool same = m_transaction.active && m_transaction.slot == slot && m_transaction.sense == sense &&
        m_transaction.revision == revision && m_transaction.total == total && m_transaction.selected == selected;
    if (current.revision != revision && !(same && m_transaction.complete && current.revision == revision + 1)) return NRF_ERROR_INVALID_STATE;
    if (same && m_transaction.complete && !total) return NRF_SUCCESS;
    if (!same) {
        if (start) return NRF_ERROR_INVALID_STATE;
        m_transaction.active = false;
        m_meta_tx.active = false;
        memset(m_root, 0, sizeof(m_root));
        uint8_t mode = has_current ? current.mode : PROFILE_MODE_PER_FIELD;
        uint8_t timing_primary, timing_silence;
        if (has_current) {
            timing_primary = current.timing_primary;
            timing_silence = current.timing_silence;
        } else {
            profile_default_timing(sense, &timing_primary, &timing_silence);
        }
        write_root_header(m_root, 2, sense, mode, total, selected, revision + 1, timing_primary, timing_silence, 0);
        m_transaction.active = true; m_transaction.complete = false;
        m_transaction.slot = slot; m_transaction.sense = sense;
        m_transaction.revision = revision; m_transaction.total = total; m_transaction.selected = selected;
        m_transaction.received = 0;
    }
    unsigned entry_size = sense == TAG_SENSE_HF ? 2 : PROFILE_LF_ENTRY_SIZE;
    for (unsigned i = 0; i < count; i++) {
        const uint8_t *entry = entries + i * entry_size;
        if (sense == TAG_SENSE_LF) { if (!valid_lf(entry)) return NRF_ERROR_INVALID_DATA; }
        else {
            uint16_t key = be16(entry);
            if ((key != 2 && (key < 0x10 || key >= 0x4000)) || !fds_is_exists(SLOT_FILE(slot), key)) return NRF_ERROR_INVALID_DATA;
            if (key != 2) {
                fds_record_desc_t desc;
                fds_flash_record_t record;
                if (!open_record(slot, key, &desc, &record)) return NRF_ERROR_INVALID_DATA;
                const uint8_t *data = record.p_data;
                bool valid = record.p_header->length_words >= 4 && data[0] == 200 && data[1] == 1;
                if (fds_record_close(&desc) != NRF_SUCCESS || !valid) return NRF_ERROR_INVALID_DATA;
            }
        }
    }
    unsigned page_index = start / PROFILE_PAGE_CARDS;
    if (start < m_transaction.received) {
        uint8_t previous[PROFILE_PAGE_CARDS * PROFILE_LF_ENTRY_SIZE] __attribute__((aligned(4)));
        uint16_t size = sizeof(previous);
        if (!fds_read_sync(SLOT_FILE(slot), be16(m_root + ROOT_HEADER_V2 + page_index * 2), &size, previous) ||
            count * entry_size > size || memcmp(previous, entries, count * entry_size)) return NRF_ERROR_INVALID_DATA;
        if (m_transaction.complete || m_transaction.received != total) return NRF_SUCCESS;
    } else if (start != m_transaction.received) return NRF_ERROR_INVALID_STATE;
    else if (count) {
        uint16_t page_key;
        if (!matching_page(slot, sense, start, count * entry_size, entries, &page_key)) {
            ret_code_t result = allocate_key(slot, sense, &page_key);
            if (result != NRF_SUCCESS) return result;
            uint8_t page[PROFILE_PAGE_CARDS * PROFILE_LF_ENTRY_SIZE] __attribute__((aligned(4))) = {0};
            memcpy(page, entries, count * entry_size);
            result = fds_write_sync_result(SLOT_FILE(slot), page_key, count * entry_size, page);
            if (result != NRF_SUCCESS) return result;
        }
        put16(m_root + ROOT_HEADER_V2 + page_index * 2, page_key);
        m_transaction.received += count;
    }
    if (m_transaction.received != total) return NRF_SUCCESS;
    ret_code_t result = fds_write_sync_result(SLOT_FILE(slot), root_key(sense), ROOT_HEADER_V2 + page_count(total) * 2, m_root);
    if (result == NRF_SUCCESS) {
        m_transaction.complete = true;
        if (total) profile_runtime_pos_set(sense, slot, selected);
        else profile_runtime_pos_clear(sense);
        cleanup(slot, sense);
    }
    return result;
}

static bool read_root_preserving(uint8_t slot, tag_sense_type_t sense, profile_list_info_t *info, uint16_t *size_out, bool *has_meta_out) {
    uint16_t size = sizeof(m_root);
    if (!fds_read_sync(SLOT_FILE(slot), root_key(sense), &size, m_root)) return false;
    unsigned pages_offset = 0;
    bool has_meta = false;
    if (!parse_root_header(m_root, size, sense, info, &pages_offset, &has_meta)) return false;
    unsigned payload_bytes = page_count(info->count) * (has_meta ? 4u : 2u);
    if (ROOT_HEADER_V2 + payload_bytes > sizeof(m_root)) return false;
    if (pages_offset != ROOT_HEADER_V2) {
        memmove(m_root + ROOT_HEADER_V2, m_root + pages_offset, payload_bytes);
    }
    write_root_header(m_root, has_meta ? 3 : 2, sense, info->mode, info->count, info->selected, info->revision,
        info->timing_primary, info->timing_silence, has_meta ? ROOT_FLAG_META : 0);
    *size_out = (uint16_t)(ROOT_HEADER_V2 + payload_bytes);
    if (has_meta_out) *has_meta_out = has_meta;
    return true;
}

// A button press must never replace a host's partially staged list or upload.
static bool append_busy(void) {
    return (m_transaction.active && !m_transaction.complete) ||
        (m_meta_tx.active && !m_meta_tx.complete) ||
        (m_upload_state.active && !m_upload_state.complete);
}

static void make_lf_entry(uint8_t *entry, tag_specific_type_t type, const uint8_t *id, uint32_t frequency) {
    put16(entry, type);
    memset(entry + 2, 0, LF_MAX_TAG_ID_SIZE);
    memcpy(entry + 2, id, lf_tag_id_size(type));
    put32(entry + 18, frequency);
}

static bool import_legacy(uint8_t slot, tag_sense_type_t sense, tag_specific_type_t type,
    profile_list_info_t *info, uint8_t *page) {
    info->mode = PROFILE_MODE_PER_FIELD;
    profile_default_timing(sense, &info->timing_primary, &info->timing_silence);
    if (type == TAG_TYPE_UNDEFINED || !fds_is_exists(SLOT_FILE(slot), sense)) return true;
    info->count = 1;
    if (sense == TAG_SENSE_HF) {
        put16(page, TAG_SENSE_HF);
        return true;
    }

    uint8_t raw[LF_CYCLE_SIZE] __attribute__((aligned(4))) = {0};
    uint16_t length = sizeof(raw);
    if (!fds_read_sync(SLOT_FILE(slot), sense, &length, raw) || !lf_tag_id_size(type) ||
            length < lf_tag_id_size(type)) return false;
    if (lf_cycle_has_list(raw, length)) {
        info->count = raw[LF_CYCLE_COUNT];
        lf_cycle_settings_t settings = lf_cycle_settings(raw, length);
        info->mode = settings.mode;
        info->timing_primary = settings.bursts;
        info->timing_silence = settings.silence;
    }
    make_lf_entry(page, type, raw, lf_cycle_freq(raw, length, 0));
    for (uint8_t i = 1; i < info->count; i++) {
        const uint8_t *extra = raw + LF_CYCLE_EXTRAS + (i - 1) * LF_CYCLE_ENTRY_SIZE;
        make_lf_entry(page + i * PROFILE_LF_ENTRY_SIZE, be16(extra), extra + 2, lf_cycle_freq(raw, length, i));
    }
    return true;
}

static ret_code_t write_append_page(uint8_t slot, tag_sense_type_t sense, uint8_t *key_out,
    uint8_t *page, uint16_t length) {
    uint16_t key;
    ret_code_t result = allocate_key(slot, sense, &key);
    if (result != NRF_SUCCESS) return result;
    result = fds_write_sync_result(SLOT_FILE(slot), key, length, page);
    if (result == NRF_SUCCESS) put16(key_out, key);
    return result;
}

// Copy only the last page and its metadata. Publish both with one root write.
static ret_code_t append_entry(uint8_t slot, tag_sense_type_t sense, tag_specific_type_t legacy_type,
    const uint8_t *entry) {
    // Completed transactions can no longer answer retries once their scratch root is reused.
    m_transaction.active = false;
    m_meta_tx.active = false;
    profile_list_info_t info = {0};
    bool stored = fds_is_exists(SLOT_FILE(slot), root_key(sense));
    bool has_meta = false;
    uint16_t root_size = 0;
    uint8_t page[PROFILE_PAGE_CARDS * PROFILE_LF_ENTRY_SIZE] __attribute__((aligned(4))) = {0};
    unsigned stride = sense == TAG_SENSE_HF ? 2 : PROFILE_LF_ENTRY_SIZE;
    unsigned in_page = 0;
    uint16_t meta_length = 0;
    memset(m_meta_page, 0, sizeof(m_meta_page));
    if (stored) {
        if (!read_root_preserving(slot, sense, &info, &root_size, &has_meta)) return NRF_ERROR_INVALID_DATA;
        if (info.count == UINT16_MAX) return FDS_ERR_NO_SPACE_IN_FLASH;
        in_page = info.count % PROFILE_PAGE_CARDS;
        if (in_page) {
            uint16_t start = info.count - in_page;
            uint16_t key, size = sizeof(page);
            uint8_t returned;
            if (!get_page_key(slot, sense, start, &key) || !fds_read_sync(SLOT_FILE(slot), key, &size, page) ||
                    size < in_page * stride || !profile_meta_page_read(slot, sense, start, in_page,
                        m_meta_page, sizeof(m_meta_page), &meta_length, &returned, NULL) || returned != in_page)
                return NRF_ERROR_INVALID_DATA;
        }
    } else {
        if (!import_legacy(slot, sense, legacy_type, &info, page)) return NRF_ERROR_INVALID_DATA;
        in_page = info.count;
        meta_length = in_page * 2;
        if (in_page) {
            uint8_t nick[40] __attribute__((aligned(4))) = {0};
            uint16_t size = sizeof(nick);
            uint16_t file = FDS_SLOT_TAG_NICK_NAME_FILE_ID_BASE + slot;
            if (fds_read_sync(file, sense, &size, nick) && nick[0] <= PROFILE_META_MAX_NAME && nick[0] < size) {
                memcpy(m_meta_page + 1, nick, nick[0] + 1);
                meta_length += nick[0];
            }
        }
    }

    unsigned old_pages = page_count(info.count);
    unsigned pages = page_count(info.count + 1);
    if (ROOT_HEADER_V2 + pages * 4 > sizeof(m_root)) return FDS_ERR_NO_SPACE_IN_FLASH;
    root_size = ROOT_HEADER_V2 + pages * 4;
    uint8_t *keys = m_root + ROOT_HEADER_V2;
    uint8_t *meta_keys = keys + pages * 2;
    if (has_meta) memmove(meta_keys, keys + old_pages * 2, old_pages * 2);
    else memset(meta_keys, 0, pages * 2);
    memcpy(page + in_page * stride, entry, stride);
    static const uint8_t cloned[] = {0, 6, 'C', 'l', 'o', 'n', 'e', 'd'};
    memcpy(m_meta_page + meta_length, cloned, sizeof(cloned));

    unsigned offset = (pages - 1) * 2;
    ret_code_t result = write_append_page(slot, sense, keys + offset, page, (in_page + 1) * stride);
    if (result != NRF_SUCCESS) return result;
    result = write_append_page(slot, sense, meta_keys + offset, m_meta_page, meta_length + sizeof(cloned));
    if (result != NRF_SUCCESS) return result;
    write_root_header(m_root, 3, sense, info.mode, info.count + 1, info.count, info.revision + 1,
        info.timing_primary, info.timing_silence, ROOT_FLAG_META);
    result = fds_write_sync_result(SLOT_FILE(slot), root_key(sense), root_size, m_root);
    if (result == NRF_SUCCESS) profile_runtime_pos_set(sense, slot, info.count);
    return result;
}

ret_code_t profile_append_lf(uint8_t slot, tag_specific_type_t legacy_type, tag_specific_type_t type, const uint8_t *id) {
    if (slot >= 8 || !lf_tag_id_size(type)) return NRF_ERROR_INVALID_PARAM;
    if (append_busy()) return NRF_ERROR_BUSY;
    uint8_t entry[PROFILE_LF_ENTRY_SIZE];
    make_lf_entry(entry, type, id, LF_FREQ_DEFAULT_HZ);
    ret_code_t result = append_entry(slot, TAG_SENSE_LF, legacy_type, entry);
    cleanup(slot, TAG_SENSE_LF);
    return result;
}

ret_code_t profile_append_hf(uint8_t slot, tag_specific_type_t legacy_type, tag_specific_type_t type,
    uint16_t length, const uint8_t *data) {
    if (slot >= 8) return NRF_ERROR_INVALID_PARAM;
    if (append_busy()) return NRF_ERROR_BUSY;
    uint16_t key;
    ret_code_t result = allocate_key(slot, TAG_SENSE_HF, &key);
    if (result != NRF_SUCCESS) return result;
    result = hf_storage_write_card(SLOT_FILE(slot), key, type, length, data);
    if (result == NRF_SUCCESS) {
        uint8_t entry[2];
        put16(entry, key);
        result = append_entry(slot, TAG_SENSE_HF, legacy_type, entry);
    }
    cleanup(slot, TAG_SENSE_HF);
    return result;
}

ret_code_t profile_list_select(uint8_t slot, tag_sense_type_t sense, uint32_t revision, uint16_t index) {
    profile_list_info_t info;
    if (!profile_list_info(slot, sense, &info) || revision != info.revision || index >= info.count) return NRF_ERROR_INVALID_STATE;
    if ((m_transaction.active && !m_transaction.complete) || (m_meta_tx.active && !m_meta_tx.complete)) return NRF_ERROR_BUSY;
    uint16_t root_size = 0;
    if (!read_root_preserving(slot, sense, &info, &root_size, NULL)) return NRF_ERROR_INVALID_DATA;
    put16(m_root + 6, index);
    put32(m_root + 8, revision + 1);
    m_transaction.active = false;
    m_meta_tx.active = false;
    ret_code_t result = fds_write_sync_result(SLOT_FILE(slot), root_key(sense), root_size, m_root);
    if (result == NRF_SUCCESS) {
        profile_runtime_pos_set(sense, slot, index);
    }
    return result;
}

ret_code_t profile_list_set_mode(uint8_t slot, tag_sense_type_t sense, uint32_t revision,
    uint8_t mode, uint8_t timing_primary, uint8_t timing_silence) {
    if (slot >= 8 || (sense != TAG_SENSE_HF && sense != TAG_SENSE_LF) ||
        !profile_mode_valid(sense, mode, timing_primary, timing_silence)) return NRF_ERROR_INVALID_PARAM;
    profile_list_info_t info;
    if (!profile_list_info(slot, sense, &info) || revision != info.revision) return NRF_ERROR_INVALID_STATE;
    if ((m_transaction.active && !m_transaction.complete) || (m_meta_tx.active && !m_meta_tx.complete)) return NRF_ERROR_BUSY;
    uint16_t root_size = 0;
    bool has_meta = false;
    if (!read_root_preserving(slot, sense, &info, &root_size, &has_meta)) return NRF_ERROR_INVALID_DATA;
    write_root_header(m_root, has_meta ? 3 : 2, sense, mode, info.count, info.selected, revision + 1,
        timing_primary, timing_silence, has_meta ? ROOT_FLAG_META : 0);
    m_transaction.active = false;
    m_meta_tx.active = false;
    ret_code_t result = fds_write_sync_result(SLOT_FILE(slot), root_key(sense), root_size, m_root);
    if (result == NRF_SUCCESS) {
        invalidate_active_color(sense, slot);
    }
    return result;
}

bool profile_meta_page_read(uint8_t slot, tag_sense_type_t sense, uint16_t start, uint8_t max_entries,
    uint8_t *out, uint16_t out_capacity, uint16_t *out_len, uint8_t *returned_out, profile_list_info_t *info_out) {
    if (slot >= 8 || (sense != TAG_SENSE_HF && sense != TAG_SENSE_LF) || !max_entries || max_entries > PROFILE_PAGE_CARDS)
        return false;
    profile_list_info_t info = {0};
    if (!profile_list_info(slot, sense, &info)) return false;
    if (start > info.count) return false;
    uint8_t count = (uint8_t)((info.count - start > max_entries) ? max_entries : (info.count - start));
    uint16_t written = 0;
    unsigned pos = start;
    unsigned remaining = count;
    while (remaining > 0) {
        unsigned page_idx = pos / PROFILE_PAGE_CARDS;
        unsigned in_page = pos % PROFILE_PAGE_CARDS;
        unsigned page_total = info.count - page_idx * PROFILE_PAGE_CARDS;
        if (page_total > PROFILE_PAGE_CARDS) page_total = PROFILE_PAGE_CARDS;
        unsigned take = page_total - in_page;
        if (take > remaining) take = remaining;
        uint16_t mkey = 0;
        if (!get_meta_page_key(slot, sense, page_idx, &mkey)) return false;
        if (mkey == 0) {
            if ((unsigned)(out_capacity - written) < take * 2u) return false;
            for (unsigned i = 0; i < take; i++) {
                out[written++] = 0;
                out[written++] = 0;
            }
        } else {
            fds_record_desc_t desc;
            fds_flash_record_t record;
            if (!open_record(slot, mkey, &desc, &record)) return false;
            const uint8_t *p = record.p_data;
            uint16_t plen = (uint16_t)(record.p_header->length_words * 4u);
            uint16_t exact_len = 0;
            bool ok = validate_meta_packed(p, plen, (uint8_t)page_total, true, &exact_len);
            if (ok) {
                uint16_t off = 0;
                for (unsigned i = 0; i < in_page; i++) {
                    off = meta_entry_skip(p, off);
                }
                uint16_t copy_start = off;
                for (unsigned i = 0; i < take; i++) {
                    off = meta_entry_skip(p, off);
                }
                uint16_t slice_len = (uint16_t)(off - copy_start);
                if (out_capacity - written < slice_len) ok = false;
                else {
                    memcpy(out + written, p + copy_start, slice_len);
                    written += slice_len;
                }
            }
            if (fds_record_close(&desc) != NRF_SUCCESS || !ok) return false;
        }
        pos += take;
        remaining -= take;
    }
    *out_len = written;
    *returned_out = count;
    if (info_out) *info_out = info;
    return true;
}

ret_code_t profile_meta_page_write(uint8_t slot, tag_sense_type_t sense, uint32_t revision,
    uint16_t total, uint16_t start, uint8_t count, const uint8_t *packed, uint16_t packed_len) {
    if (slot >= 8 || (sense != TAG_SENSE_HF && sense != TAG_SENSE_LF) ||
        start > total || count > PROFILE_PAGE_CARDS || count > total - start || start % PROFILE_PAGE_CARDS ||
        count != (total - start > PROFILE_PAGE_CARDS ? PROFILE_PAGE_CARDS : total - start) ||
        packed_len > PROFILE_META_PAGE_MAX ||
        !validate_meta_packed(packed, packed_len, count, false, NULL))
        return NRF_ERROR_INVALID_PARAM;
    profile_list_info_t current = {0};
    if (!profile_list_info(slot, sense, &current)) return NRF_ERROR_INVALID_STATE;
    if (m_transaction.active && !m_transaction.complete) return NRF_ERROR_BUSY;
    bool same = m_meta_tx.active && m_meta_tx.slot == slot && m_meta_tx.sense == sense &&
        m_meta_tx.revision == revision && m_meta_tx.total == total;
    if (current.revision != revision && !(same && m_meta_tx.complete && current.revision == revision + 1))
        return NRF_ERROR_INVALID_STATE;
    if (current.count != total) return NRF_ERROR_INVALID_STATE;
    if (same && m_meta_tx.complete && !total) return NRF_SUCCESS;
    unsigned pages = page_count(total);
    if (ROOT_HEADER_V2 + pages * 4u > sizeof(m_root)) return NRF_ERROR_INVALID_PARAM;
    if (!same) {
        if (start) return NRF_ERROR_INVALID_STATE;
        m_meta_tx.active = false;
        uint16_t root_size = 0;
        bool had_meta = false;
        if (!read_root_preserving(slot, sense, &current, &root_size, &had_meta)) return NRF_ERROR_INVALID_DATA;
        if (!had_meta) {
            memset(m_root + ROOT_HEADER_V2 + pages * 2u, 0, pages * 2u);
        }
        write_root_header(m_root, 3, sense, current.mode, total, current.selected, revision + 1,
            current.timing_primary, current.timing_silence, ROOT_FLAG_META);
        m_meta_tx.active = true; m_meta_tx.complete = false;
        m_meta_tx.slot = slot; m_meta_tx.sense = sense;
        m_meta_tx.revision = revision; m_meta_tx.total = total;
        m_meta_tx.received = 0;
    }
    unsigned page_index = start / PROFILE_PAGE_CARDS;
    unsigned meta_keys_off = ROOT_HEADER_V2 + pages * 2u;
    if (start < m_meta_tx.received) {
        uint16_t prev_key = be16(m_root + meta_keys_off + page_index * 2u);
        uint16_t size = sizeof(m_meta_page);
        if (!prev_key || !fds_read_sync(SLOT_FILE(slot), prev_key, &size, m_meta_page) ||
            packed_len > size || memcmp(m_meta_page, packed, packed_len)) return NRF_ERROR_INVALID_DATA;
        if (m_meta_tx.complete || m_meta_tx.received != total) return NRF_SUCCESS;
    } else if (start != m_meta_tx.received) return NRF_ERROR_INVALID_STATE;
    else if (count) {
        uint16_t meta_key = 0;
        if (!matching_meta_page(slot, sense, page_index, packed_len, packed, &meta_key)) {
            ret_code_t result = allocate_key(slot, sense, &meta_key);
            if (result != NRF_SUCCESS) return result;
            memset(m_meta_page, 0, (packed_len + 3u) & ~3u);
            memcpy(m_meta_page, packed, packed_len);
            result = fds_write_sync_result(SLOT_FILE(slot), meta_key, packed_len, m_meta_page);
            if (result != NRF_SUCCESS) return result;
        }
        put16(m_root + meta_keys_off + page_index * 2u, meta_key);
        m_meta_tx.received += count;
    }
    if (m_meta_tx.received != total) return NRF_SUCCESS;
    ret_code_t result = fds_write_sync_result(SLOT_FILE(slot), root_key(sense), ROOT_HEADER_V2 + pages * 4u, m_root);
    if (result == NRF_SUCCESS) {
        m_meta_tx.complete = true;
        invalidate_active_color(sense, slot);
        cleanup(slot, sense);
    }
    return result;
}

bool profile_meta_color(uint8_t slot, tag_sense_type_t sense, uint16_t index, uint32_t *rgb_out) {
    *rgb_out = 0;
    if (slot >= 8 || (sense != TAG_SENSE_HF && sense != TAG_SENSE_LF)) return false;
    profile_list_info_t info = {0};
    if (!profile_list_info(slot, sense, &info) || index >= info.count) return false;
    unsigned page_idx = index / PROFILE_PAGE_CARDS;
    unsigned in_page = index % PROFILE_PAGE_CARDS;
    unsigned page_total = info.count - page_idx * PROFILE_PAGE_CARDS;
    if (page_total > PROFILE_PAGE_CARDS) page_total = PROFILE_PAGE_CARDS;
    uint16_t mkey = 0;
    if (!get_meta_page_key(slot, sense, page_idx, &mkey) || mkey == 0) return false;
    fds_record_desc_t desc;
    fds_flash_record_t record;
    if (!open_record(slot, mkey, &desc, &record)) return false;
    const uint8_t *p = record.p_data;
    uint16_t plen = (uint16_t)(record.p_header->length_words * 4u);
    uint16_t exact_len = 0;
    bool found = false;
    if (validate_meta_packed(p, plen, (uint8_t)page_total, true, &exact_len)) {
        uint16_t off = 0;
        for (unsigned i = 0; i < in_page; i++) {
            off = meta_entry_skip(p, off);
        }
        uint8_t fl = p[off++];
        if (fl & PROFILE_META_FLAG_GUID) off += 16u;
        if (fl & PROFILE_META_FLAG_COLOR) {
            uint32_t rgb = ((uint32_t)p[off] << 16) | ((uint32_t)p[off + 1] << 8) | p[off + 2];
            if (rgb != 0) {
                *rgb_out = rgb;
                found = true;
            }
        }
    }
    return fds_record_close(&desc) == NRF_SUCCESS && found;
}

uint32_t profile_active_color(uint8_t slot, tag_sense_type_t sense) {
    if (slot >= 8 || (sense != TAG_SENSE_HF && sense != TAG_SENSE_LF)) return 0;
    unsigned s = sense == TAG_SENSE_HF ? 0 : 1;
    if (!m_active_color_valid[slot][s]) {
        uint32_t rgb = 0;
        profile_list_info_t info = {0};
        if (profile_list_info(slot, sense, &info) && info.count > 0) {
            uint16_t index = info.selected;
            if (info.mode != PROFILE_MODE_MANUAL && info.count > 1) {
                index = profile_runtime_pos_get(sense, slot, info.count, info.selected);
            }
            profile_meta_color(slot, sense, index, &rgb);
        }
        m_active_color[slot][s] = rgb;
        m_active_color_valid[slot][s] = true;
    }
    return m_active_color[slot][s];
}

ret_code_t profile_lf_update_selected(uint8_t slot, tag_specific_type_t type, const uint8_t *id, uint32_t frequency) {
    profile_list_info_t info;
    if (!profile_list_info(slot, TAG_SENSE_LF, &info) || !info.count) return NRF_ERROR_INVALID_STATE;
    if ((m_transaction.active && !m_transaction.complete) || (m_meta_tx.active && !m_meta_tx.complete)) return NRF_ERROR_BUSY;
    uint16_t old_page;
    if (!get_page_key(slot, TAG_SENSE_LF, info.selected, &old_page)) return NRF_ERROR_INVALID_DATA;
    uint8_t page[PROFILE_PAGE_CARDS * PROFILE_LF_ENTRY_SIZE] __attribute__((aligned(4))) = {0};
    uint16_t size = sizeof(page);
    if (!fds_read_sync(SLOT_FILE(slot), old_page, &size, page)) return NRF_ERROR_INVALID_DATA;
    uint8_t *entry = page + (info.selected % PROFILE_PAGE_CARDS) * PROFILE_LF_ENTRY_SIZE;
    make_lf_entry(entry, type, id, frequency);
    if (!valid_lf(entry)) return NRF_ERROR_INVALID_DATA;
    uint16_t key;
    ret_code_t result = allocate_key(slot, TAG_SENSE_LF, &key);
    if (result != NRF_SUCCESS) return result;
    result = fds_write_sync_result(SLOT_FILE(slot), key, size, page);
    if (result != NRF_SUCCESS) return result;
    uint16_t root_size = 0;
    if (!read_root_preserving(slot, TAG_SENSE_LF, &info, &root_size, NULL)) return NRF_ERROR_INVALID_DATA;
    put16(m_root + ROOT_HEADER_V2 + (info.selected / PROFILE_PAGE_CARDS) * 2, key);
    put32(m_root + 8, info.revision + 1);
    result = fds_write_sync_result(SLOT_FILE(slot), root_key(TAG_SENSE_LF), root_size, m_root);
    if (result == NRF_SUCCESS) cleanup(slot, TAG_SENSE_LF);
    return result;
}
