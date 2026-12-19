#ifndef FDS_UTIL_H__
#define FDS_UTIL_H__

#include "fds.h"


bool fds_read_sync(uint16_t id, uint16_t key, uint16_t *length, uint8_t *buffer);
ret_code_t fds_write_sync_result(uint16_t id, uint16_t key, uint16_t length, void *buffer);
bool fds_write_sync(uint16_t id, uint16_t key, uint16_t length, void *buffer);
int fds_delete_sync(uint16_t id, uint16_t key);
bool fds_is_exists(uint16_t id, uint16_t key);
// Physical bytes occupied by valid records with this file ID and key.
bool fds_record_storage_bytes(uint16_t id, uint16_t key, uint32_t *bytes);
void fds_util_init(void);
ret_code_t fds_gc_sync(void);
bool fds_wipe(void);

#endif
