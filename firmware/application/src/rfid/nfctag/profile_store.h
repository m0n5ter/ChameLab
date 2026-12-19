#ifndef PROFILE_STORE_H
#define PROFILE_STORE_H

#include "fds_util.h"
#include "tag_base_type.h"

#define PROFILE_PAGE_CARDS 32
#define PROFILE_LF_ENTRY_SIZE 22
#define PROFILE_MANUAL_MODE 2

typedef struct {
    uint16_t count;
    uint16_t selected;
    uint32_t revision;
} profile_list_info_t;

// Missing roots retain the device's legacy single-card or LF-cycle behavior.
bool profile_list_info(uint8_t slot, tag_sense_type_t sense, profile_list_info_t *info);
bool profile_hf_key(uint8_t slot, uint16_t index, uint16_t *key);
bool profile_lf_entry(uint8_t slot, uint16_t index, uint8_t entry[PROFILE_LF_ENTRY_SIZE]);
tag_specific_type_t profile_resolve(uint8_t slot, tag_sense_type_t sense, tag_specific_type_t fallback, uint16_t *key);
ret_code_t profile_list_page(uint8_t slot, tag_sense_type_t sense, uint32_t revision,
    uint16_t total, uint16_t selected, uint16_t start, uint8_t count, const uint8_t *entries);
ret_code_t profile_list_select(uint8_t slot, tag_sense_type_t sense, uint32_t revision, uint16_t index);
ret_code_t profile_lf_update_selected(uint8_t slot, tag_specific_type_t type, const uint8_t *id, uint32_t frequency);
ret_code_t profile_hf_upload(uint8_t slot, uint16_t *key, uint16_t total, uint16_t offset,
    uint16_t length, const uint8_t *data);
bool profile_hf_record(uint8_t slot, uint16_t key, uint16_t *length, uint8_t *data);
bool profile_hf_summary(uint8_t slot, uint16_t key, uint8_t summary[22]);
bool profile_hf_read_part(uint8_t slot, uint16_t key, uint16_t offset, uint16_t length, uint8_t *data, uint16_t *total);
void profile_list_forget(uint8_t slot, tag_sense_type_t sense);
void profile_store_cleanup(void);
void profile_discard_staging(uint8_t slot, tag_sense_type_t sense);
bool profile_storage_bytes(uint8_t slot, tag_sense_type_t sense, uint32_t *bytes);

#endif
