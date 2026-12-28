#include "sdk_common.h"
#include "fds_util.h"
#include "fds_internal_defs.h"
#include "bsp_wdt.h"
#include "app_timer.h"
#include "nrf_sdh.h"
#include "nrf_fstorage.h"
#if (FDS_BACKEND == NRF_FSTORAGE_SD)
#include "nrf_fstorage_sd.h"
#elif (FDS_BACKEND == NRF_FSTORAGE_NVMC)
#include "nrf_fstorage_nvmc.h"
#else
#error Invalid FDS backend.
#endif

#define NRF_LOG_MODULE_NAME fds_sync
#include "nrf_log.h"
#include "nrf_log_ctrl.h"
#include "nrf_log_default_backends.h"
NRF_LOG_MODULE_REGISTER();


// current write record info
static struct {
    uint32_t record_id; // record id, used for sync delete
    uint16_t id;        // file id
    uint16_t key;       // file key
    bool deleting;      // sync delete waiting
    volatile bool delete_completed;
    volatile ret_code_t delete_result;
    bool waiting;       // task waiting done.
    volatile bool write_completed;
    volatile ret_code_t write_result;
    volatile bool gc_completed;
    volatile ret_code_t gc_result;
} fds_operation_info;

#define FDS_SYNC_DELETE_TIMEOUT_MS 1000U
#define FDS_SYNC_WRITE_TIMEOUT_MS  5000U
#define FDS_SYNC_GC_TIMEOUT_MS     10000U

static uint32_t m_background_record_id;
static volatile bool m_background_pending;
static volatile bool m_background_failed;

bool fds_delete_background_pending(void) {
    return m_background_pending;
}

ret_code_t fds_delete_background(fds_record_desc_t *desc) {
    if (m_background_pending || m_background_failed) return NRF_ERROR_BUSY;
    ret_code_t rc = fds_record_id_from_desc(desc, &m_background_record_id);
    if (rc != NRF_SUCCESS) return rc;
    // Set the flag before submitting: the callback may run before delete returns.
    m_background_pending = true;
    rc = fds_record_delete(desc);
    if (rc != NRF_SUCCESS) m_background_pending = false;
    return rc;
}

/**
 *The query record exists, and get the handle of the record
 */
static bool fds_find_record(uint16_t id, uint16_t key, fds_record_desc_t *desc) {
    fds_find_token_t ftok;
    memset(&ftok, 0x00, sizeof(fds_find_token_t));  // You need to be empty before use
    if (fds_record_find(id, key, desc, &ftok) == NRF_SUCCESS) {
        return true;
    }
    return false;
}

/**
 * @brief Determine whether the record exists.
 *
 * @param id record id
 * @param key record key
 * @return true on record exists
 * @return false on no found
 */
bool fds_is_exists(uint16_t id, uint16_t key) {
    fds_record_desc_t record_desc;
    if (fds_find_record(id, key, &record_desc)) {
        return true;
    }
    return false;
}

bool fds_record_storage_bytes(uint16_t id, uint16_t key, uint32_t *bytes) {
    fds_find_token_t token = {0};
    fds_record_desc_t desc;
    ret_code_t rc;
    *bytes = 0;
    while ((rc = fds_record_find(id, key, &desc, &token)) == NRF_SUCCESS) {
        fds_flash_record_t record;
        if (fds_record_open(&desc, &record) != NRF_SUCCESS) {
            return false;
        }
        *bytes += sizeof(fds_header_t) + (uint32_t)record.p_header->length_words * 4;
        if (fds_record_close(&desc) != NRF_SUCCESS) {
            return false;
        }
    }
    return rc == FDS_ERR_NOT_FOUND;
}


/**
 *Read record
 * Length: set it to max length (size of buffer)
 * After execution, length is updated to the real flash record size
 */
bool fds_read_sync(uint16_t id, uint16_t key, uint16_t *length, uint8_t *buffer) {
    ret_code_t          err_code;       //The results of the operation
    fds_flash_record_t  flash_record;   // Pointing to the actual information in Flash
    fds_record_desc_t   record_desc;    // Recorded handle
    if (fds_find_record(id, key, &record_desc)) {
        err_code = fds_record_open(&record_desc, &flash_record);            //Open the record so that it is marked as the open state
        APP_ERROR_CHECK(err_code);
        bool read = false;
        if (flash_record.p_header->length_words * 4 <= *length) {        // Read the data in Flash here to the given RAM
            // Make sure that the buffer will not overflow, read this record
            memcpy(buffer, flash_record.p_data, flash_record.p_header->length_words * 4);
            NRF_LOG_INFO("FDS read success.");
            *length = flash_record.p_header->length_words * 4;
            read = true;
        } else {
            NRF_LOG_INFO("FDS buffer too small, can't run memcpy, fds size = %d, buffer size = %d", flash_record.p_header->length_words * 4, *length);
        }
        // Close the record in every case: GC never reclaims a page that holds an open record,
        // so each read left open would pin its page until flash runs out.
        err_code = fds_record_close(&record_desc);
        APP_ERROR_CHECK(err_code);
        if (read) {
            return true;
        }
    }
    //If the correct data is not loaded, this record may not exist
    *length = 0;
    return false;
}

/**
 * There is no realization of the writing operation function of the GC process
 */
static ret_code_t fds_write_record_nogc(uint16_t id, uint16_t key, uint16_t data_length_words, void *buffer) {
    ret_code_t          err_code;       // The results of the operation
    fds_record_desc_t   record_desc;    // Recorded handle
    fds_record_t record = {             // The entity of the record is used for writing and updating the operation.
        .file_id = id, .key = key,
        .data = { .p_data = buffer, .length_words = data_length_words, }
    };
    if (fds_find_record(id, key, &record_desc)) {   // Find a record with specified characteristics
        if (m_background_pending) {
            uint32_t record_id;
            err_code = fds_record_id_from_desc(&record_desc, &record_id);
            if (err_code != NRF_SUCCESS) return err_code;
            if (record_id == m_background_record_id) return NRF_ERROR_BUSY;
        }
        //If you can find this record, we can perform the update operation
        NRF_LOG_INFO("Search FileID: 0x%04x, FileKey: 0x%04x is found, will update.", id, key);
        err_code = fds_record_update(&record_desc, &record);
        if (err_code != NRF_SUCCESS) {
            NRF_LOG_INFO("Record update request failed!");
        } // Don't NRF_LOG if request succeeded, it would be interrupted by NRF_LOG in record handler
    } else {
        // Unable to find effective records, we will write for the first time
        NRF_LOG_INFO("Search FileID: 0x%04x, FileKey: 0x%04x no found, will create.", id, key);
        err_code = fds_record_write(&record_desc, &record);
        if (err_code != NRF_SUCCESS) {
            NRF_LOG_INFO("Record creation request failed!");
        } // Don't NRF_LOG if request succeeded, it would be interrupted by NRF_LOG in record handler
    }
    return err_code;
}

/**
 * Write record
 */
ret_code_t fds_write_sync_result(uint16_t id, uint16_t key, uint16_t length, void *buffer) {
    // Make only one task running
    APP_ERROR_CHECK_BOOL(!fds_operation_info.waiting);
    if (length == 0) {
        return NRF_ERROR_INVALID_LENGTH;
    }
    // write or update record info cache
    fds_operation_info.id = id;
    fds_operation_info.key = key;
    fds_operation_info.write_completed = false;
    fds_operation_info.waiting = true;
    uint16_t data_length_words = ((length - 1) / 4) + 1;

    ret_code_t err_code = fds_write_record_nogc(id, key, data_length_words, buffer);
    if (err_code == FDS_ERR_NO_SPACE_IN_FLASH) {
        NRF_LOG_INFO("FDS no space, gc auto start.");
        err_code = fds_gc_sync();
        if (err_code == NRF_SUCCESS) {
            NRF_LOG_INFO("FDS auto gc success, write record continue.");
            err_code = fds_write_record_nogc(id, key, data_length_words, buffer);
        } else {
            fds_operation_info.waiting = false;
            return err_code;
        }
    }
    if (err_code == NRF_SUCCESS) {
        bool sd_enabled = nrf_sdh_is_enabled();
        uint32_t started = sd_enabled ? app_timer_cnt_get() : 0;
        while (!fds_operation_info.write_completed) {
            if (sd_enabled && app_timer_cnt_diff_compute(app_timer_cnt_get(), started) >= APP_TIMER_TICKS(FDS_SYNC_WRITE_TIMEOUT_MS)) {
                NRF_LOG_WARNING("FDS write timed out");
                fds_operation_info.waiting = false;
                return FDS_ERR_OPERATION_TIMEOUT;
            }
            bsp_wdt_feed();
            __NOP();
        }
        err_code = fds_operation_info.write_result;
    }
    if (err_code != NRF_SUCCESS) {
        NRF_LOG_ERROR("FDS write failed: %d", err_code);
    }
    fds_operation_info.waiting = false;
    return err_code;
}

bool fds_write_sync(uint16_t id, uint16_t key, uint16_t length, void *buffer) {
    return fds_write_sync_result(id, key, length, buffer) == NRF_SUCCESS;
}

/*
 * Delete Record
 */
int fds_delete_sync(uint16_t id, uint16_t key) {
    int                 delete_count = 0;
    fds_record_desc_t   record_desc;
    ret_code_t          err_code;
    while (fds_find_record(id, key, &record_desc)) {
        if (fds_record_id_from_desc(&record_desc, &fds_operation_info.record_id) != NRF_SUCCESS) break;
        if (m_background_pending && m_background_record_id == fds_operation_info.record_id) break;
        fds_operation_info.delete_completed = false;
        fds_operation_info.delete_result = FDS_ERR_INTERNAL;
        fds_operation_info.deleting = true;
        err_code = fds_record_delete(&record_desc);
        if (err_code != NRF_SUCCESS) {
            fds_operation_info.deleting = false;
            break;
        }
        bool sd_enabled = nrf_sdh_is_enabled();
        uint32_t started = sd_enabled ? app_timer_cnt_get() : 0;
        while (!fds_operation_info.delete_completed) {
            if (sd_enabled && app_timer_cnt_diff_compute(app_timer_cnt_get(), started) >= APP_TIMER_TICKS(FDS_SYNC_DELETE_TIMEOUT_MS)) {
                NRF_LOG_WARNING("FDS delete timed out");
                fds_operation_info.deleting = false;
                return delete_count;
            }
            bsp_wdt_feed();
            __NOP();
        }; //Waiting for operation to complete
        fds_operation_info.deleting = false;
        if (fds_operation_info.delete_result != NRF_SUCCESS) {
            NRF_LOG_WARNING("FDS delete failed: %d", fds_operation_info.delete_result);
            break;
        }
        delete_count++;
    }
    return delete_count;
}

/**
 *FDS event callback
 */
static void fds_evt_handler(fds_evt_t const *p_evt) {
    // Match only the active union member. Peer Manager events have different
    // file/key pairs or record IDs, even when a record ID exceeds 0xBFFF.
    switch (p_evt->id) {
        case FDS_EVT_INIT: {
            if (p_evt->result == NRF_SUCCESS) {
                NRF_LOG_INFO("NRF52 FDS libraries init success.");
            } else {
                NRF_LOG_INFO("NRF52 FDS libraries init failed");
                APP_ERROR_CHECK(p_evt->result);
            }
        }
        break;
        case FDS_EVT_WRITE:
        case FDS_EVT_UPDATE: {
            if (fds_operation_info.waiting && p_evt->write.file_id == fds_operation_info.id &&
                    p_evt->write.record_key == fds_operation_info.key) {
                fds_operation_info.write_result = p_evt->result;
                fds_operation_info.write_completed = true;
            }
        }
        break;
        case FDS_EVT_DEL_RECORD: {
            if (m_background_pending && p_evt->del.record_id == m_background_record_id) {
                m_background_failed = p_evt->result != NRF_SUCCESS;
                m_background_pending = false;
                if (m_background_failed) NRF_LOG_WARNING("Background delete failed");
                break;
            }
            if (fds_operation_info.deleting && p_evt->del.record_id == fds_operation_info.record_id) {
                // Only match our active sync delete; Peer Manager deletes are handled by PM itself.
                fds_operation_info.delete_result = p_evt->result;
                fds_operation_info.delete_completed = true;
            }
        }
        break;
        case FDS_EVT_GC: {
            fds_operation_info.gc_result = p_evt->result;
            fds_operation_info.gc_completed = true;
        }
        break;
        default: {
            // nothing to do...
        } break;
    }
}

/**
 *Initialize the FDS library of NRF52
 */
void fds_util_init() {
    // reset waiting flags
    fds_operation_info.waiting = false;
    fds_operation_info.deleting = false;
    //Register the incident first
    ret_code_t err_code = fds_register(fds_evt_handler);
    APP_ERROR_CHECK(err_code);
    //Start the initialization FDS library
    err_code = fds_init();
    APP_ERROR_CHECK(err_code);
}

ret_code_t fds_gc_sync(void) {
    fds_operation_info.gc_completed = false;
    ret_code_t err_code = fds_gc();
    if (err_code != NRF_SUCCESS) return err_code;
    bool sd_enabled = nrf_sdh_is_enabled();
    uint32_t started = sd_enabled ? app_timer_cnt_get() : 0;
    while (!fds_operation_info.gc_completed) {
        if (sd_enabled && app_timer_cnt_diff_compute(app_timer_cnt_get(), started) >= APP_TIMER_TICKS(FDS_SYNC_GC_TIMEOUT_MS)) {
            NRF_LOG_WARNING("FDS gc timed out");
            return FDS_ERR_OPERATION_TIMEOUT;
        }
        bsp_wdt_feed();
        __NOP();
    }
    return fds_operation_info.gc_result;
}

static bool fds_next_record_delete_sync() {
    fds_find_token_t  tok   = {0};
    fds_record_desc_t desc  = {0};
    if (fds_record_iterate(&desc, &tok) != NRF_SUCCESS) {
        NRF_LOG_INFO("No more records to delete");
        return false;
    }

    if (fds_record_id_from_desc(&desc, &fds_operation_info.record_id) != NRF_SUCCESS) {
        return false;
    }
    if (m_background_pending && m_background_record_id == fds_operation_info.record_id) {
        uint32_t started = app_timer_cnt_get();
        while (m_background_pending) {
            if (app_timer_cnt_diff_compute(app_timer_cnt_get(), started) >= APP_TIMER_TICKS(FDS_SYNC_DELETE_TIMEOUT_MS)) {
                return false;
            }
            bsp_wdt_feed();
            __NOP();
        }
        return true;
    }
    NRF_LOG_INFO("Deleting record with id=%08x", fds_operation_info.record_id);

    fds_operation_info.delete_completed = false;
    fds_operation_info.delete_result = FDS_ERR_INTERNAL;
    fds_operation_info.deleting = true;
    ret_code_t rc = fds_record_delete(&desc);
    if (rc != NRF_SUCCESS) {
        fds_operation_info.deleting = false;
        NRF_LOG_WARNING("Record id=%08x deletion failed with rc=%d!", fds_operation_info.record_id, rc);
        return false;
    }

    uint32_t started = app_timer_cnt_get();
    while (!fds_operation_info.delete_completed) {
        if (app_timer_cnt_diff_compute(app_timer_cnt_get(), started) >= APP_TIMER_TICKS(FDS_SYNC_DELETE_TIMEOUT_MS)) {
            fds_operation_info.deleting = false;
            NRF_LOG_WARNING("Record id=%08x deletion timed out!", fds_operation_info.record_id);
            return false;
        }
        bsp_wdt_feed();
        __NOP();
    }
    fds_operation_info.deleting = false;
    if (fds_operation_info.delete_result != NRF_SUCCESS) {
        NRF_LOG_WARNING("Record id=%08x deletion event failed: %d", fds_operation_info.record_id, fds_operation_info.delete_result);
        return false;
    }

    NRF_LOG_INFO("Record id=%08x deleted successfully", fds_operation_info.record_id);
    return true;
}

static volatile bool m_wipe_erase_done;
static volatile ret_code_t m_wipe_erase_result;

static void wipe_fs_evt_handler(nrf_fstorage_evt_t *p_evt) {
    if (p_evt->id == NRF_FSTORAGE_EVT_ERASE_RESULT) {
        m_wipe_erase_result = p_evt->result;
        m_wipe_erase_done = true;
    }
}

NRF_FSTORAGE_DEF(nrf_fstorage_t m_wipe_fs) = {
    .evt_handler = wipe_fs_evt_handler,
};

static void fds_flash_bounds(uint32_t *start_addr, uint32_t *end_addr) {
    uint32_t const bootloader_addr = BOOTLOADER_ADDRESS;
    uint32_t const page_sz = NRF_FICR->CODEPAGESIZE;
    uint32_t const code_sz = NRF_FICR->CODESIZE;
    uint32_t const flash_end = (bootloader_addr != 0xFFFFFFFFUL) ? bootloader_addr : (code_sz * page_sz);
    uint32_t const end = flash_end - (FDS_PHY_PAGES_RESERVED * FDS_PHY_PAGE_SIZE * sizeof(uint32_t));
    uint32_t const size = FDS_PHY_PAGES * FDS_PHY_PAGE_SIZE * sizeof(uint32_t);
    *end_addr = end;
    *start_addr = end - size;
}

static bool fds_scan_valid_data_pages(uint32_t reserved_bytes, fds_storage_summary_t *summary) {
    uint32_t start_addr = 0;
    uint32_t end_addr = 0;
    fds_flash_bounds(&start_addr, &end_addr);
    (void)end_addr;

    uint32_t const vpage_words = FDS_PAGE_SIZE;
    uint32_t const page_usable_words = vpage_words - FDS_PAGE_TAG_SIZE;
    uint32_t const page_usable_bytes = page_usable_words * sizeof(uint32_t);

    uint32_t data_pages = 0;
    uint32_t used_words_total = 0;
    uint32_t dirty_words_total = 0;
    uint32_t largest_contig_words = 0;

    for (uint32_t i = 0; i < FDS_VIRTUAL_PAGES; i++) {
        uint32_t const *page = (uint32_t const *)start_addr + (i * vpage_words);
        if (page[FDS_PAGE_TAG_WORD_0] != FDS_PAGE_TAG_MAGIC ||
                page[FDS_PAGE_TAG_WORD_1] != FDS_PAGE_TAG_DATA) {
            continue;
        }

        data_pages++;
        uint32_t const *page_end = page + vpage_words;
        uint32_t const *cursor = page + FDS_PAGE_TAG_SIZE;
        uint32_t page_used_words = 0;
        uint32_t page_dirty_words = 0;

        while (cursor < page_end && *cursor != FDS_ERASED_WORD) {
            fds_header_t const *hdr = (fds_header_t const *)cursor;
            uint32_t rec_words = FDS_HEADER_SIZE + (uint32_t)hdr->length_words;
            if (rec_words > (uint32_t)(page_end - cursor)) {
                uint32_t tail_words = (uint32_t)(page_end - cursor);
                page_used_words = page_usable_words;
                page_dirty_words += tail_words;
                break;
            }
            page_used_words += rec_words;
            if (hdr->file_id == FDS_FILE_ID_INVALID ||
                    hdr->record_key == FDS_RECORD_KEY_DIRTY ||
                    hdr->record_id == FDS_ERASED_WORD) {
                page_dirty_words += rec_words;
            }
            cursor += rec_words;
        }

        uint32_t contig_words = page_usable_words - page_used_words;
        if (contig_words > largest_contig_words) {
            largest_contig_words = contig_words;
        }
        used_words_total += page_used_words;
        dirty_words_total += page_dirty_words;
    }

    if (data_pages == 0) {
        return false;
    }

    uint32_t const total = data_pages * page_usable_bytes;
    uint32_t const written_used = used_words_total * sizeof(uint32_t);
    uint32_t const dirty = dirty_words_total * sizeof(uint32_t);
    if (written_used > total || dirty > written_used || reserved_bytes > total - written_used) {
        return false;
    }

    uint32_t const used = written_used + reserved_bytes;
    uint32_t largest_contig = largest_contig_words * sizeof(uint32_t);
    uint32_t const free_now = total - used;
    if (largest_contig > free_now) {
        largest_contig = free_now;
    }

    summary->total_bytes = total;
    summary->page_usable_bytes = page_usable_bytes;
    summary->used_bytes = used;
    summary->dirty_bytes = dirty;
    summary->free_after_gc_bytes = total - used + dirty;
    summary->largest_contig_bytes = largest_contig;
    summary->reserved_bytes = reserved_bytes;
    return true;
}

bool fds_get_storage_summary(bool allow_gc, fds_storage_summary_t *summary) {
    if (summary == NULL) {
        return false;
    }

    fds_stat_t stat;
    if (fds_stat(&stat) != NRF_SUCCESS) {
        return false;
    }

    // Heal a corrupt record header via GC when all virtual pages belong to FDS and RF is idle.
    if (allow_gc && stat.pages_available == FDS_VIRTUAL_PAGES && stat.corruption) {
        if (fds_gc_sync() == NRF_SUCCESS && fds_stat(&stat) != NRF_SUCCESS) {
            return false;
        }
    }

    if (stat.pages_available == FDS_VIRTUAL_PAGES && !stat.corruption) {
        const uint32_t data_pages = FDS_VIRTUAL_PAGES - 1;
        const uint32_t page_tag_bytes = FDS_PAGE_TAG_SIZE * sizeof(uint32_t);
        const uint32_t page_usable = FDS_VIRTUAL_PAGE_SIZE * sizeof(uint32_t) - page_tag_bytes;
        const uint32_t total = data_pages * page_usable;
        const uint32_t raw_used = (uint32_t)stat.words_used * sizeof(uint32_t);
        if (raw_used >= data_pages * page_tag_bytes) {
            const uint32_t used = raw_used - data_pages * page_tag_bytes;
            const uint32_t dirty = (uint32_t)stat.freeable_words * sizeof(uint32_t);
            const uint32_t reserved = (uint32_t)stat.words_reserved * sizeof(uint32_t);
            if (used <= total && dirty <= used && reserved <= used - dirty) {
                summary->total_bytes = total;
                summary->page_usable_bytes = page_usable;
                summary->used_bytes = used;
                summary->dirty_bytes = dirty;
                summary->free_after_gc_bytes = total - used + dirty;
                summary->largest_contig_bytes = (uint32_t)stat.largest_contig * sizeof(uint32_t);
                summary->reserved_bytes = reserved;
                return true;
            }
        }
    }

    // Nordic's fds_stat() scans FDS_PAGE_UNDEFINED pages as if they held records, poisoning
    // totals and corruption. Fall back to scanning valid FDS_PAGE_DATA pages directly.
    return fds_scan_valid_data_pages((uint32_t)stat.words_reserved * sizeof(uint32_t), summary);
}

static bool fds_page_is_erased(uint32_t const *page) {
    for (uint32_t i = 0; i < FDS_PAGE_SIZE; i++) {
        if (page[i] != FDS_ERASED_WORD) {
            return false;
        }
    }
    return true;
}

static bool fds_erase_undefined_pages(void) {
    uint32_t start_addr = 0;
    uint32_t end_addr = 0;
    fds_flash_bounds(&start_addr, &end_addr);

    bool fs_ready = false;
    uint32_t const vpage_words = FDS_PAGE_SIZE;

    for (uint32_t i = 0; i < FDS_VIRTUAL_PAGES; i++) {
        uint32_t const *page = (uint32_t const *)start_addr + (i * vpage_words);
        bool is_fds_page = (page[FDS_PAGE_TAG_WORD_0] == FDS_PAGE_TAG_MAGIC) &&
                           (page[FDS_PAGE_TAG_WORD_1] == FDS_PAGE_TAG_DATA ||
                            page[FDS_PAGE_TAG_WORD_1] == FDS_PAGE_TAG_SWAP);
        if (is_fds_page || fds_page_is_erased(page)) {
            continue;
        }

        if (!fs_ready) {
            m_wipe_fs.start_addr = start_addr;
            m_wipe_fs.end_addr = end_addr;
#if (FDS_BACKEND == NRF_FSTORAGE_SD)
            ret_code_t rc = nrf_fstorage_init(&m_wipe_fs, &nrf_fstorage_sd, NULL);
#elif (FDS_BACKEND == NRF_FSTORAGE_NVMC)
            ret_code_t rc = nrf_fstorage_init(&m_wipe_fs, &nrf_fstorage_nvmc, NULL);
#endif
            if (rc != NRF_SUCCESS) {
                return false;
            }
            fs_ready = true;
        }

        m_wipe_erase_done = false;
        m_wipe_erase_result = NRF_ERROR_INTERNAL;
        ret_code_t rc = nrf_fstorage_erase(&m_wipe_fs, (uint32_t)page, FDS_PHY_PAGES_IN_VPAGE, NULL);
        if (rc != NRF_SUCCESS) {
            return false;
        }
        while (!m_wipe_erase_done) {
            bsp_wdt_feed();
            __NOP();
        }
        if (m_wipe_erase_result != NRF_SUCCESS) {
            return false;
        }
    }

    return true;
}

bool fds_wipe(void) {
    NRF_LOG_INFO("Full fds wipe requested");
    while (fds_next_record_delete_sync()) {
        bsp_wdt_feed();
    }
    bool gc_ok = fds_gc_sync() == NRF_SUCCESS;
    bool erase_ok = fds_erase_undefined_pages();
    return gc_ok && erase_ok;
}
