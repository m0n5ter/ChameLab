#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "app_status.h"
#include "tag_base_type.h"

#define ALIGN_U32
#define NRF_LOG_INFO(...) ((void)0);
#define NRF_LOG_ERROR(...) ((void)0);
#define DEVICE_MODE_TAG 0
#define DEVICE_MODE_READER 1
#define LF_EM410X_TAG_ID_SIZE 5
#define LF_EM410X_ELECTRA_TAG_ID_SIZE 13
#define LF_IOPROX_TAG_ID_SIZE 16
#define LF_HIDPROX_TAG_ID_SIZE 13
#define LF_VIKING_TAG_ID_SIZE 4
#define LF_JABLOTRON_TAG_ID_SIZE 5

typedef struct { uint8_t *buffer; size_t length; } tag_data_buffer_t;
typedef struct { uint16_t id, key; } fds_slot_record_map_t;

static uint8_t card_data[152];
static tag_data_buffer_t buffer = {card_data, sizeof(card_data)};
static tag_slot_specific_type_t types;
static uint8_t mode;
static bool reader_owns_pwm, sensing, card_present;
static unsigned lf_scans, hf_scans, restarts, saves;
static tag_specific_type_t detected_type;

static uint8_t tag_emulation_get_slot(void) { return 0; }
static uint8_t get_device_mode(void) { return mode; }
static void tag_emulation_get_specific_types_by_slot(uint8_t slot, tag_slot_specific_type_t *out) {
    assert(slot == 0);
    *out = types;
}
static tag_data_buffer_t *get_buffer_by_tag_type(tag_specific_type_t type) {
    return type == TAG_TYPE_UNDEFINED ? NULL : &buffer;
}
static void tag_emulation_sense_end(void) { sensing = false; }
static void tag_emulation_sense_run(void) {
    // LF reader and emulator both initialize PWM0: the real driver rejects the second owner.
    assert(!reader_owns_pwm);
    sensing = true;
    restarts++;
}
static void reader_mode_enter(void) {
    tag_emulation_sense_end();
    reader_owns_pwm = true;
    mode = DEVICE_MODE_READER;
}
static void tag_mode_enter(void) {
    reader_owns_pwm = false;
    mode = DEVICE_MODE_TAG;
    tag_emulation_sense_run();
}
static void bsp_delay_ms(uint16_t ms) { (void)ms; }
static void offline_status_ok(void) { }
static void offline_status_error(void) { }
static uint8_t scan_lf(uint8_t *out, bool em410x) {
    assert(reader_owns_pwm && !sensing);
    lf_scans++;
    memset(out, 0x42, 16);
    if (em410x) {
        out[0] = detected_type >> 8;
        out[1] = detected_type;
    }
    return card_present ? STATUS_LF_TAG_OK : STATUS_LF_TAG_NO_FOUND;
}
static uint8_t scan_em410x(uint8_t *out) { return scan_lf(out, true); }
static uint8_t scan_viking(uint8_t *out) { return scan_lf(out, false); }
static uint8_t scan_jablotron(uint8_t *out) { return scan_lf(out, false); }
static uint8_t scan_hidprox(uint8_t *out, uint8_t format) {
    assert(format == 0);
    return scan_lf(out, false);
}
static uint8_t scan_ioprox(uint8_t *out, uint8_t format) {
    assert(format == 0);
    return scan_lf(out, false);
}
static void tag_emulation_change_type(uint8_t slot, tag_specific_type_t type) {
    assert(slot == 0);
    types.tag_lf = type;
}
static void tag_emulation_load_by_buffer(tag_specific_type_t type, bool crc) {
    assert(type == types.tag_lf && !crc && !sensing);
}
static void tag_emulation_save(void) { saves++; }
static void get_fds_map_by_slot_sense_type_for_nick(uint8_t slot, tag_sense_type_t sense,
                                                  fds_slot_record_map_t *map) {
    assert(slot == 0 && sense == TAG_SENSE_LF);
    map->id = 1;
    map->key = 2;
}
static void fds_write_sync(uint16_t id, uint16_t key, size_t size, uint8_t *data) {
    assert(id == 1 && key == 2 && size == 36);
    assert(data[0] == 6 && memcmp(data + 1, "cloned", 6) == 0);
}
static void btn_fn_copy_hf(uint8_t slot, tag_specific_type_t type) {
    assert(slot == 0 && type == types.tag_hf);
    assert(reader_owns_pwm && !sensing);
    hf_scans++;
}

#include "offline_copy_under_test.c"

static void check_copy(bool start_in_reader, bool present, tag_specific_type_t lf_type,
                       tag_specific_type_t detected) {
    types.tag_lf = lf_type;
    types.tag_hf = TAG_TYPE_MIFARE_1024;
    mode = start_in_reader ? DEVICE_MODE_READER : DEVICE_MODE_TAG;
    reader_owns_pwm = start_in_reader;
    sensing = !start_in_reader;
    card_present = present;
    detected_type = detected;
    lf_scans = hf_scans = restarts = saves = 0;
    memset(card_data, 0, sizeof(card_data));

    btn_fn_copy_ic_uid();

    assert(mode == (start_in_reader ? DEVICE_MODE_READER : DEVICE_MODE_TAG));
    assert(reader_owns_pwm == start_in_reader);
    assert(sensing == !start_in_reader);
    assert(restarts == (start_in_reader ? 0U : 1U));
    assert(hf_scans == 1);
    assert(lf_scans == (lf_type == TAG_TYPE_UNDEFINED ? 0U : 1U));
    assert(saves == (present && lf_type != TAG_TYPE_UNDEFINED ? 1U : 0U));
    if (saves) assert(card_data[0] == 0x42);
}

int main(void) {
    const tag_specific_type_t lf_types[] = {TAG_TYPE_UNDEFINED, TAG_TYPE_EM410X,
        TAG_TYPE_EM410X_ELECTRA, TAG_TYPE_HID_PROX, TAG_TYPE_IOPROX,
        TAG_TYPE_VIKING, TAG_TYPE_JABLOTRON};
    for (unsigned reader = 0; reader < 2; reader++) {
        for (unsigned present = 0; present < 2; present++) {
            for (size_t i = 0; i < sizeof(lf_types) / sizeof(lf_types[0]); i++) {
                check_copy(reader, present, lf_types[i], TAG_TYPE_EM410X);
                check_copy(reader, present, lf_types[i], TAG_TYPE_EM410X_ELECTRA);
            }
        }
    }
    puts("Offline copying preserves radio ownership and restores the original mode (56 cases).");
    return 0;
}
