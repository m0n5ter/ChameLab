#include <assert.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#define NFC_TAG_MF1_BLOCK_MAX 256
#define NFC_TAG_MF1_DATA_SIZE 16
#define NRF_LOG_INFO(...) ((void)0)
#define NRF_LOG_ERROR(...) ((void)0)
#define STATUS_SUCCESS 0x68
#define STATUS_PAR_ERR 0x60

#include "mf1_prng_types.h"

_Static_assert(offsetof(nfc_tag_mf1_information_t, config) == offsetof(legacy_information_t, config), "Config flags must stay at their old offset");
_Static_assert(offsetof(nfc_tag_mf1_information_t, memory) == offsetof(legacy_information_t, memory), "Dump offset must match stock firmware");
_Static_assert(sizeof(nfc_tag_mf1_information_t) == sizeof(legacy_information_t), "Base struct size must match stock firmware");
_Static_assert(sizeof(nfc_tag_mf1_information_t) + 6 <= 4500, "Extended 4K record must fit in HF buffer");

typedef enum {
    TAG_TYPE_UNDEFINED, TAG_TYPE_MIFARE_Mini, TAG_TYPE_MIFARE_1024,
    TAG_TYPE_MIFARE_2048, TAG_TYPE_MIFARE_4096
} tag_specific_type_t;
typedef struct { uint16_t length; uint8_t *buffer; } tag_data_buffer_t;
typedef struct { void *(*get_coll_res)(void); void (*cb_state)(void); void (*cb_reset)(void); } nfc_tag_14a_handler_t;
typedef struct { uint16_t status; uint16_t length; uint8_t data[5]; } data_frame_tx_t;

static nfc_tag_mf1_information_t *m_tag_information;
static tag_specific_type_t m_tag_type;
static uint32_t m_prng_state;
static bool reset_enabled;
static void *get_mifare_coll_res(void) { return NULL; }
static void nfc_tag_mf1_state_handler(void) { }
static void nfc_tag_mf1_reset_handler(void) { }
static void nfc_tag_14a_set_handler(nfc_tag_14a_handler_t *handler) { }
static void nfc_tag_14a_set_reset_enable(bool enabled) { reset_enabled = enabled; }
static uint32_t prng_successor(uint32_t value, uint32_t clocks) { return value + clocks; }
static void num_to_bytes(uint32_t value, size_t count, uint8_t *bytes) {
    while (count > 0) { bytes[--count] = (uint8_t)value; value >>= 8; }
}
static uint32_t bytes_to_num(const uint8_t *bytes, size_t count) {
    uint32_t value = 0;
    for (size_t i = 0; i < count; i++) value = (value << 8) | bytes[i];
    return value;
}
static data_frame_tx_t *data_frame_make(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    static data_frame_tx_t frame;
    frame.status = status;
    frame.length = length;
    assert(length <= sizeof(frame.data));
    if (length > 0) memcpy(frame.data, data, length);
    return &frame;
}

#include "mf1_prng_under_test.c"

static void fill_legacy_card(legacy_information_t *old, tag_specific_type_t type) {
    memset(old, 0, sizeof(*old));
    old->config.prng_type = 2;
    old->config.mode_gen1a_magic = 1;
    old->config.detection_enable = 1;
    old->config.field_off_do_reset = 1;
    old->config.mode_block_write = NFC_TAG_MF1_WRITE_DENIED;
    old->res_coll.uid[0] = 0x42;
    for (int b = 0; b < get_block_max_by_tag_type(type); b++)
        for (int c = 0; c < 16; c++) old->memory[b][c] = (uint8_t)(b ^ c ^ 0xA5);
}

static void legacy_slot(uint8_t storage[4500], tag_specific_type_t type) {
    legacy_information_t old;
    fill_legacy_card(&old, type);
    memset(storage, 0, 4500);
    memcpy(storage, &old, get_base_information_size_by_tag_type(type));
    tag_data_buffer_t buffer = { 4500, storage };
    int loaded = nfc_tag_mf1_data_loadcb(type, &buffer);
    assert(loaded == get_information_size_by_tag_type(type));
    assert(m_tag_type == type);
    assert(reset_enabled);
    assert(m_tag_information->res_coll.uid[0] == 0x42);
    assert(m_tag_information->config.prng_type == 2);
    assert(m_tag_information->config.mode_gen1a_magic && m_tag_information->config.detection_enable);
    assert(m_tag_information->config.mode_block_write == NFC_TAG_MF1_WRITE_DENIED);
    assert(!m_tag_information->config.legacy_shifted_nonce);
    assert(nfc_tag_mf1_get_static_nonce() == 0x01020304);
    assert(memcmp(m_tag_information->memory, old.memory, get_block_max_by_tag_type(type) * 16) == 0);
    // Stock firmware reads the same buffer cleanly without any shift.
    const legacy_information_t *stock = (const legacy_information_t *)storage;
    assert(memcmp(stock->memory, old.memory, get_block_max_by_tag_type(type) * 16) == 0);
}

static void shifted_slot(uint8_t storage[4500], tag_specific_type_t type, uint32_t expected_nonce) {
    legacy_information_t expected;
    fill_legacy_card(&expected, type);
    uint8_t shifted_buf[sizeof(shifted_information_t) + 16];
    memset(shifted_buf, 0, sizeof(shifted_buf));
    shifted_information_t *shifted = (shifted_information_t *)shifted_buf;
    shifted->res_coll = expected.res_coll;
    shifted->config.prng_type = 0;
    shifted->config.mode_gen1a_magic = expected.config.mode_gen1a_magic;
    shifted->config.detection_enable = expected.config.detection_enable;
    shifted->config.field_off_do_reset = expected.config.field_off_do_reset;
    shifted->config.mode_block_write = expected.config.mode_block_write;
    shifted->config.legacy_shifted_nonce = 1;
    num_to_bytes(expected_nonce, 4, shifted->config.static_nonce);
    memcpy(shifted->memory, expected.memory, get_block_max_by_tag_type(type) * 16);

    memset(storage, 0, 4500);
    memcpy(storage, shifted_buf, get_base_information_size_by_tag_type(type) + 4);
    tag_data_buffer_t buffer = { 4500, storage };
    int loaded = nfc_tag_mf1_data_loadcb(type, &buffer);
    assert(loaded == get_base_information_size_by_tag_type(type));
    assert(!m_tag_information->config.legacy_shifted_nonce);
    assert(nfc_tag_mf1_get_static_nonce() == expected_nonce);
    assert(memcmp(m_tag_information->memory, expected.memory, get_block_max_by_tag_type(type) * 16) == 0);
    // Reloading the migrated slot reports the full extended size and preserves the nonce.
    assert(nfc_tag_mf1_data_loadcb(type, &buffer) == get_information_size_by_tag_type(type));
    assert(nfc_tag_mf1_get_static_nonce() == expected_nonce);
}

int main(void) {
    uint8_t storage[4500];
    for (tag_specific_type_t type = TAG_TYPE_MIFARE_Mini; type <= TAG_TYPE_MIFARE_4096; type++) {
        legacy_slot(storage, type);
        shifted_slot(storage, type, 0x11223344);
    }
    shifted_slot(storage, TAG_TYPE_MIFARE_1024, 0);

    const uint32_t values[] = { 0, 0x11223344, 0xFFFFFFFF };
    for (size_t i = 0; i < sizeof(values) / sizeof(values[0]); i++) {
        nfc_tag_mf1_set_prng_type(0);
        nfc_tag_mf1_set_static_nonce(values[i]);
        for (int nested = 0; nested <= 1; nested++) {
            uint8_t nonce[4];
            nfc_tag_mf1_random_nonce(nonce, nested != 0);
            assert(bytes_to_num(nonce, 4) == values[i]);
        }
        // Reloading a persisted new slot must neither migrate it twice nor replace zero.
        uint8_t persisted[4500];
        memcpy(persisted, storage, sizeof(persisted));
        tag_data_buffer_t buffer = { sizeof(storage), storage };
        nfc_tag_mf1_data_loadcb(TAG_TYPE_MIFARE_4096, &buffer);
        assert(memcmp(persisted, storage, sizeof(storage)) == 0);
        assert(nfc_tag_mf1_get_static_nonce() == values[i]);
    }

    // If stock firmware overwrites and drops the trailing extension, loading resets to 0x01020304 without corrupting blocks.
    legacy_slot(storage, TAG_TYPE_MIFARE_1024);

    uint8_t extended[] = {0, 0x11, 0x22, 0x33, 0x44};
    assert(cmd_processor_mf1_set_prng_type(4041, 0, 5, extended)->status == STATUS_SUCCESS);
    data_frame_tx_t *reply = cmd_processor_mf1_get_prng_type(4040, 0, 0, NULL);
    assert(reply->length == 5 && memcmp(reply->data, extended, 5) == 0);
    uint8_t legacy[] = {1};
    assert(cmd_processor_mf1_set_prng_type(4041, 0, 1, legacy)->status == STATUS_SUCCESS);
    assert(nfc_tag_mf1_get_static_nonce() == 0x11223344);
    assert(cmd_processor_mf1_set_prng_type(4041, 0, 0, NULL)->status == STATUS_PAR_ERR);
    extended[0] = 3;
    assert(cmd_processor_mf1_set_prng_type(4041, 0, 5, extended)->status == STATUS_PAR_ERR);
    assert(nfc_tag_mf1_get_prng_type() == 1 && nfc_tag_mf1_get_static_nonce() == 0x11223344);
    return 0;
}
