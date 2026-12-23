#ifndef HF_COMPACT_STORAGE_H
#define HF_COMPACT_STORAGE_H

#include "fds_util.h"
#include "tag_base_type.h"

bool hf_storage_read(uint16_t file_id, uint16_t key, tag_specific_type_t type,
                     uint16_t *length, uint8_t *buffer);
bool hf_storage_is_compact(uint16_t file_id, uint16_t key);
bool hf_storage_validate_record(const uint8_t *data, uint16_t length);
ret_code_t hf_storage_write(uint16_t file_id, uint16_t key, tag_specific_type_t type,
                           uint16_t length, const uint8_t *buffer);

#endif
