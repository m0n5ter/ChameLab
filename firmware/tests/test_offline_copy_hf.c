#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "app_status.h"
#include "tag_base_type.h"

// Keep production emulator layouts while replacing their hardware dependencies.
#define NFC_TAG_H
#define NETDATA_H
#define PACKED __attribute__((packed))
typedef struct { uint16_t length; uint8_t *buffer; uint16_t *crc; } tag_data_buffer_t;
#include "nfc_mf1.h"
#include "nfc_mf0_ntag.h"
#include "nfc_14a_4.h"
#include "nfc_seos.h"
#include "offline_copy_picc_type.h"
#define NRF_LOG_INFO(...) ((void)0)
#define NRF_LOG_ERROR(...) ((void)0)

static union { uint32_t align; uint8_t data[4500]; } memory;
static tag_data_buffer_t buffer = { sizeof(memory.data), memory.data, NULL };
static tag_slot_specific_type_t types;
static picc_14a_tag_t scanned;
static bool present, antenna, enabled, factory_ok = true;
static unsigned factories, copied;
static uint8_t version[8];
static bool has_version, ulc;

static tag_data_buffer_t *get_buffer_by_tag_type(tag_specific_type_t type) {
    return type == TAG_TYPE_UNDEFINED ? NULL : &buffer;
}
static void tag_emulation_get_specific_types_by_slot(uint8_t slot, tag_slot_specific_type_t *out) {
    assert(slot == 0);
    *out = types;
}
static bool tag_emulation_factory_data(uint8_t slot, tag_specific_type_t type) {
    assert(slot == 0 && type != TAG_TYPE_UNDEFINED && types.tag_hf == TAG_TYPE_UNDEFINED && !antenna);
    factories++;
    if (!factory_ok) return false;
    memset(memory.data, 0, sizeof(memory.data));
    return true;
}
static void tag_emulation_change_type(uint8_t slot, tag_specific_type_t type) {
    assert(slot == 0 && types.tag_hf == TAG_TYPE_UNDEFINED);
    types.tag_hf = type;
}
static void tag_emulation_slot_set_enable(uint8_t slot, tag_sense_type_t sense, bool enable) {
    assert(slot == 0 && sense == TAG_SENSE_HF && enable);
    enabled = true;
}
static void offline_copy_set_nick(uint8_t slot, tag_sense_type_t sense) {
    assert(slot == 0 && sense == TAG_SENSE_HF && enabled);
    copied++;
}
static void pcd_14a_reader_reset(void) { }
static void pcd_14a_reader_antenna_on(void) { antenna = true; }
static void pcd_14a_reader_antenna_off(void) { antenna = false; }
static void bsp_delay_ms(unsigned ms) { assert(ms == 8 && antenna); }
static uint8_t pcd_14a_reader_scan_auto(picc_14a_tag_t *out) {
    assert(antenna);
    *out = scanned;
    return present ? STATUS_HF_TAG_OK : STATUS_HF_TAG_NO;
}
static uint8_t pcd_14a_reader_raw_cmd(bool open, bool wait, bool crc, bool select, bool keep,
    bool check_crc, uint16_t timeout, uint16_t bits, uint8_t *command, uint8_t *reply,
    uint16_t *length, uint16_t capacity) {
    assert(antenna && open && wait && crc && select && keep && check_crc && timeout == 50 && capacity == 128);
    *length = 0;
    if (bits == 8 && command[0] == 0x60 && has_version) {
        memcpy(reply, version, sizeof(version));
        *length = sizeof(version);
        return STATUS_HF_TAG_OK;
    }
    if (bits == 16 && command[0] == 0x1A && command[1] == 0 && ulc) {
        reply[0] = 0xAF;
        *length = 9;
        return STATUS_HF_TAG_OK;
    }
    return STATUS_HF_TAG_NO;
}

#include "offline_copy_hf_under_test.c"

static void check_copy(tag_specific_type_t existing, tag_specific_type_t expected, uint8_t sak) {
    types.tag_hf = existing;
    types.tag_lf = TAG_TYPE_EM410X;
    memset(memory.data, 0, sizeof(memory.data));
    enabled = antenna = false;
    present = true;
    factories = copied = 0;
    scanned = (picc_14a_tag_t){ .uid = { 1, 2, 3, 4, 5, 6, 7 }, .uid_len = 7,
        .sak = sak, .atqa = { 0x44, 0 }, .ats = { 3, 0x75, 0x77 }, .ats_len = 3 };
    assert(btn_fn_copy_hf(0, existing));
    assert(!antenna && enabled && copied == 1 && factories == (existing == TAG_TYPE_UNDEFINED ? 1U : 0U));
    assert(types.tag_hf == expected && types.tag_lf == TAG_TYPE_EM410X);
    nfc_tag_14a_coll_res_entity_t *coll = (void *)memory.data;
    assert(coll->size == 7 && memcmp(coll->uid, scanned.uid, 7) == 0 && coll->sak[0] == sak);
    assert(coll->ats.length == 3 && memcmp(coll->ats.data, scanned.ats, 3) == 0);
    if (expected >= TAG_TYPE_MIFARE_Mini && expected <= TAG_TYPE_MIFARE_4096) {
        nfc_tag_mf1_information_t *info = (void *)memory.data;
        assert(info->config.detection_enable && !info->config.use_mf1_coll_res);
    } else if (expected != TAG_TYPE_HF14A_4) {
        nfc_tag_mf0_ntag_information_t *info = (void *)memory.data;
        assert(info->config.detection_enable);
    }
}

int main(void) {
    check_copy(TAG_TYPE_UNDEFINED, TAG_TYPE_MIFARE_Mini, 0x09);
    check_copy(TAG_TYPE_UNDEFINED, TAG_TYPE_MIFARE_1024, 0x08);
    check_copy(TAG_TYPE_UNDEFINED, TAG_TYPE_MIFARE_2048, 0x19);
    check_copy(TAG_TYPE_UNDEFINED, TAG_TYPE_MIFARE_4096, 0x18);
    check_copy(TAG_TYPE_UNDEFINED, TAG_TYPE_HF14A_4, 0x20);
    check_copy(TAG_TYPE_UNDEFINED, TAG_TYPE_MF0ICU1, 0);
    ulc = true;
    check_copy(TAG_TYPE_UNDEFINED, TAG_TYPE_MF0ICU2, 0);
    ulc = false;
    has_version = true;
    const uint8_t sizes[] = { 0x0B, 0x0E, 0x0F, 0x11, 0x13 };
    const tag_specific_type_t ntag[] = { TAG_TYPE_NTAG_210, TAG_TYPE_NTAG_212, TAG_TYPE_NTAG_213, TAG_TYPE_NTAG_215, TAG_TYPE_NTAG_216 };
    for (unsigned i = 0; i < sizeof(sizes); i++) {
        version[2] = 4;
        version[6] = sizes[i];
        check_copy(TAG_TYPE_UNDEFINED, ntag[i], 0);
    }
    version[2] = 3;
    version[6] = 0x0B;
    check_copy(TAG_TYPE_UNDEFINED, TAG_TYPE_MF0UL11, 0);
    version[6] = 0x0E;
    check_copy(TAG_TYPE_UNDEFINED, TAG_TYPE_MF0UL21, 0);
    // Existing types keep their emulator, but enable nonce/password capture on every copy.
    check_copy(TAG_TYPE_MIFARE_1024, TAG_TYPE_MIFARE_1024, 0x18);
    check_copy(TAG_TYPE_NTAG_215, TAG_TYPE_NTAG_215, 0);
    types.tag_hf = TAG_TYPE_UNDEFINED;
    present = enabled = false;
    factories = copied = 0;
    assert(!btn_fn_copy_hf(0, TAG_TYPE_UNDEFINED));
    assert(types.tag_hf == TAG_TYPE_UNDEFINED && !enabled && factories == 0 && copied == 0);
    present = true;
    factory_ok = false;
    assert(!btn_fn_copy_hf(0, TAG_TYPE_UNDEFINED));
    assert(types.tag_hf == TAG_TYPE_UNDEFINED && !enabled && copied == 0);
    puts("Empty HF sides initialize from scanned identity and enable nonce/password capture.");
    return 0;
}
