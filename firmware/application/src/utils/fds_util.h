#ifndef FDS_UTIL_H__
#define FDS_UTIL_H__

#include "fds.h"


typedef struct {
    uint32_t total_bytes;
    uint32_t page_usable_bytes;
    uint32_t used_bytes;
    uint32_t dirty_bytes;
    uint32_t free_after_gc_bytes;
    uint32_t largest_contig_bytes;
    uint32_t reserved_bytes;
} fds_storage_summary_t;

bool fds_read_sync(uint16_t id, uint16_t key, uint16_t *length, uint8_t *buffer);
ret_code_t fds_write_sync_result(uint16_t id, uint16_t key, uint16_t length, void *buffer);
bool fds_write_sync(uint16_t id, uint16_t key, uint16_t length, void *buffer);
int fds_delete_sync(uint16_t id, uint16_t key);
// Queue one orphan deletion independently of synchronous FDS operations.
ret_code_t fds_delete_background(fds_record_desc_t *desc);
bool fds_delete_background_pending(void);
bool fds_is_exists(uint16_t id, uint16_t key);
// Physical bytes occupied by valid records with this file ID and key.
bool fds_record_storage_bytes(uint16_t id, uint16_t key, uint32_t *bytes);
bool fds_get_storage_summary(bool allow_gc, fds_storage_summary_t *summary);
void fds_util_init(void);
ret_code_t fds_gc_sync(void);
bool fds_wipe(void);

#endif
