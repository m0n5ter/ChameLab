#ifndef PROFILE_STORE_H
#define PROFILE_STORE_H

#include "fds_util.h"
#include "tag_base_type.h"

#define PROFILE_PAGE_CARDS          32
#define PROFILE_LF_ENTRY_SIZE       22
#define PROFILE_META_FLAG_GUID      0x01u
#define PROFILE_META_FLAG_COLOR     0x02u
#define PROFILE_META_MAX_NAME       32
#define PROFILE_META_ENTRY_MAX      (1 + 16 + 3 + 1 + PROFILE_META_MAX_NAME)
#define PROFILE_META_PAGE_MAX       (PROFILE_PAGE_CARDS * PROFILE_META_ENTRY_MAX)

#define PROFILE_MODE_PER_FIELD      0
#define PROFILE_MODE_WHILE_PRESENT  1
#define PROFILE_MODE_MANUAL         2
#define PROFILE_MANUAL_MODE         PROFILE_MODE_MANUAL

#define PROFILE_HF_DWELL_DEFAULT    10   /* 1.0 s in 100 ms units */
#define PROFILE_HF_DWELL_MIN        1    /* 0.1 s */
#define PROFILE_HF_DWELL_MAX        100  /* 10.0 s */
#define PROFILE_HF_SILENCE_DEFAULT  3    /* 0.3 s in 100 ms units */
#define PROFILE_SILENCE_MAX         30   /* 3.0 s in 100 ms units */
#define PROFILE_LF_BURSTS_DEFAULT   1
#define PROFILE_LF_BURSTS_MAX       10
#define PROFILE_LF_SILENCE_DEFAULT  0

typedef struct {
    uint16_t count;
    uint16_t selected;
    uint32_t revision;
    uint8_t mode;
    uint8_t timing_primary;
    uint8_t timing_silence;
} profile_list_info_t;

// Missing roots retain the device's legacy single-card or LF-cycle behavior.
bool profile_list_info(uint8_t slot, tag_sense_type_t sense, profile_list_info_t *info);
bool profile_mode_valid(tag_sense_type_t sense, uint8_t mode, uint8_t timing_primary, uint8_t timing_silence);
void profile_default_timing(tag_sense_type_t sense, uint8_t *timing_primary, uint8_t *timing_silence);
bool profile_hf_key(uint8_t slot, uint16_t index, uint16_t *key);
bool profile_lf_entry(uint8_t slot, uint16_t index, uint8_t entry[PROFILE_LF_ENTRY_SIZE]);
tag_specific_type_t profile_resolve_index(uint8_t slot, tag_sense_type_t sense, uint16_t index,
    tag_specific_type_t fallback, uint16_t *key);
tag_specific_type_t profile_resolve(uint8_t slot, tag_sense_type_t sense, tag_specific_type_t fallback, uint16_t *key);
ret_code_t profile_list_page(uint8_t slot, tag_sense_type_t sense, uint32_t revision,
    uint16_t total, uint16_t selected, uint16_t start, uint8_t count, const uint8_t *entries);
ret_code_t profile_append_lf(uint8_t slot, tag_specific_type_t legacy_type, tag_specific_type_t type, const uint8_t *id);
ret_code_t profile_append_hf(uint8_t slot, tag_specific_type_t legacy_type, tag_specific_type_t type,
    uint16_t length, const uint8_t *data);
ret_code_t profile_list_select(uint8_t slot, tag_sense_type_t sense, uint32_t revision, uint16_t index);
ret_code_t profile_list_set_mode(uint8_t slot, tag_sense_type_t sense, uint32_t revision,
    uint8_t mode, uint8_t timing_primary, uint8_t timing_silence);
bool profile_meta_page_read(uint8_t slot, tag_sense_type_t sense, uint16_t start, uint8_t max_entries,
    uint8_t *out, uint16_t out_capacity, uint16_t *out_len, uint8_t *returned_out, profile_list_info_t *info_out);
ret_code_t profile_meta_page_write(uint8_t slot, tag_sense_type_t sense, uint32_t revision,
    uint16_t total, uint16_t start, uint8_t count, const uint8_t *packed, uint16_t packed_len);
bool profile_meta_color(uint8_t slot, tag_sense_type_t sense, uint16_t index, uint32_t *rgb_out);
uint32_t profile_active_color(uint8_t slot, tag_sense_type_t sense);
ret_code_t profile_lf_update_selected(uint8_t slot, tag_specific_type_t type, const uint8_t *id, uint32_t frequency);
ret_code_t profile_hf_upload(uint8_t slot, uint16_t *key, uint16_t total, uint16_t offset,
    uint16_t length, const uint8_t *data);
bool profile_hf_record(uint8_t slot, uint16_t key, uint16_t *length, uint8_t *data);
bool profile_hf_summary(uint8_t slot, uint16_t key, uint8_t summary[22]);
bool profile_hf_read_part(uint8_t slot, uint16_t key, uint16_t offset, uint16_t length, uint8_t *data, uint16_t *total);
void profile_list_forget(uint8_t slot, tag_sense_type_t sense);
void profile_store_cleanup(void);
// Startup only. Queue at most one delete and return whether more work remains.
bool profile_store_cleanup_step(void);
void profile_discard_staging(uint8_t slot, tag_sense_type_t sense);
bool profile_storage_bytes(uint8_t slot, tag_sense_type_t sense, uint32_t *bytes);

// Retention-backed runtime position for automatic cycling (survives System OFF in .noinit RAM).
uint16_t profile_runtime_pos_get(tag_sense_type_t sense, uint8_t slot, uint16_t count, uint16_t fallback);
void profile_runtime_pos_set(tag_sense_type_t sense, uint8_t slot, uint16_t index);
void profile_runtime_pos_clear(tag_sense_type_t sense);

#endif
