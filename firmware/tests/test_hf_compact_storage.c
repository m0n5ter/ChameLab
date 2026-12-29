#include "hf_compact_storage.h"
#include "hf_compact_record.h"
#include "profile_store.h"
#include "nfc_mf1.h"
#include "nfc_mf0_ntag.h"
#include "nfc_14a_4.h"
#include "nfc_seos.h"
#include <assert.h>
#include <stddef.h>
#include <string.h>

static tag_slot_config_t slotConfig;
static uint8_t m_slot_scratch_hf[4500] ALIGN_U32;
static hf_slot_settings_t settings;
const hf_slot_settings_t *tag_emulation_hf_settings(uint8_t slot) {
    assert(slot == 0);
    return &settings;
}

void tag_emulation_set_hf_settings(uint8_t slot, const hf_slot_settings_t *value) {
    assert(slot == 0);
    settings = *value;
}

static uint8_t stored[4500] ALIGN_U32;
static uint8_t input[4500] ALIGN_U32;
static uint8_t output[4500] ALIGN_U32;
static uint16_t stored_length;
static ret_code_t write_error;
static unsigned opened;

int nfc_tag_mf1_get_fds_save_size(tag_specific_type_t type) {
    return sizeof(nfc_tag_14a_coll_res_entity_t) + sizeof(nfc_tag_mf1_configure_t) + hf_compact_memory_size(type) + 6;
}
int nfc_tag_mf0_ntag_get_fds_save_size(tag_specific_type_t type) {
    return sizeof(nfc_tag_mf0_ntag_information_t) + hf_compact_memory_size(type);
}
uint32_t nfc_tag_mf1_read_static_nonce_from_buffer(tag_specific_type_t type, const uint8_t *buffer) {
    const uint8_t *ext = buffer + nfc_tag_mf1_get_fds_save_size(type) - 6;
    if (ext[0] != 90 || ext[1] != 165) return 0x01020304;
    return (uint32_t)ext[2] << 24 | (uint32_t)ext[3] << 16 | (uint32_t)ext[4] << 8 | ext[5];
}
void nfc_tag_mf1_write_static_nonce_to_buffer(tag_specific_type_t type, uint8_t *buffer, uint32_t nonce) {
    uint8_t *ext = buffer + nfc_tag_mf1_get_fds_save_size(type) - 6;
    ext[0] = 90;
    ext[1] = 165;
    for (unsigned i = 0; i < 4; i++) ext[2 + i] = nonce >> (24 - i * 8);
}

ret_code_t fds_write_sync_result(uint16_t id, uint16_t key, uint16_t size, void *buffer) {
    (void)id; (void)key;
    if (write_error) return write_error;
    assert(size <= sizeof(stored));
    memcpy(stored, buffer, size);
    stored_length = (size + 3) & ~3;
    memset(stored + size, 0, stored_length - size);
    return NRF_SUCCESS;
}
bool fds_read_sync(uint16_t id, uint16_t key, uint16_t *size, uint8_t *buffer) {
    (void)id; (void)key;
    if (!stored_length || stored_length > *size) return false;
    memcpy(buffer, stored, stored_length);
    *size = stored_length;
    return true;
}
ret_code_t fds_record_find(uint16_t id, uint16_t key, fds_record_desc_t *desc, fds_find_token_t *token) {
    (void)id; (void)key; (void)desc; (void)token;
    return stored_length ? NRF_SUCCESS : 1;
}
ret_code_t fds_record_open(fds_record_desc_t *desc, fds_flash_record_t *record) {
    (void)desc;
    static fds_header_t header;
    opened++;
    header.length_words = stored_length / 4;
    record->p_header = &header;
    record->p_data = stored;
    return NRF_SUCCESS;
}
ret_code_t fds_record_close(fds_record_desc_t *desc) {
    (void)desc;
    assert(opened > 0);
    opened--;
    return NRF_SUCCESS;
}

static void roundtrip(tag_specific_type_t type, uint16_t size) {
    assert(hf_storage_write(0x1100, 2, type, size, input) == NRF_SUCCESS);
    assert(hf_storage_is_compact(0x1100, 2));
    assert(opened == 0);
    uint16_t capacity = sizeof(output);
    assert(hf_storage_read(0x1100, 2, type, &capacity, output));
    assert(memcmp(input, output, size) == 0);
    // Failed writes preserve the prior flash record.
    uint8_t previous[4500];
    memcpy(previous, stored, stored_length);
    write_error = 123;
    assert(hf_storage_write(0x1100, 2, type, size, input) == 123);
    assert(memcmp(previous, stored, stored_length) == 0);
    write_error = 0;
    // Invalid compact data cannot replace the destination RAM contents.
    memset(output, 85, sizeof(output));
    stored[1] = 255;
    capacity = sizeof(output);
    assert(!hf_storage_read(0x1100, 2, type, &capacity, output));
    for (size_t i = 0; i < sizeof(output); i++) assert(output[i] == 85);
}

static uint8_t legacy_cards[3][4500] ALIGN_U32;
static uint16_t legacy_lengths[3];

bool profile_list_info(uint8_t slot, tag_sense_type_t sense, profile_list_info_t *list) {
    assert(sense == TAG_SENSE_HF);
    if (slot != 0) return false;
    *list = (profile_list_info_t){.count = 3, .selected = 2};
    return true;
}

tag_specific_type_t profile_resolve_index(uint8_t slot, tag_sense_type_t sense, uint16_t index,
        tag_specific_type_t fallback, uint16_t *key) {
    if (slot != 0) return fallback;
    assert(sense == TAG_SENSE_HF && index < 3);
    *key = 16 + index;
    return index == 1 ? TAG_TYPE_NTAG_216 : TAG_TYPE_MIFARE_4096;
}

static bool read_legacy(uint16_t id, uint16_t key, tag_specific_type_t type, uint16_t *length, uint8_t *buffer) {
    assert(key >= 16 && key < 19);
    stored_length = legacy_lengths[key - 16];
    memcpy(stored, legacy_cards[key - 16], stored_length);
    return hf_storage_read(id, key, type, length, buffer);
}

bool nfc_tag_mf1_normalize_buffer(tag_specific_type_t type, uint8_t *buffer) {
    (void)type;
    (void)buffer;
    return false;
}

#define hf_storage_read read_legacy
#include "slot_settings_under_test.c"
#undef hf_storage_read

static void test_settings_migration(void) {
    assert(offsetof(tag_slot_config_t, hf_settings) == 68);
    assert(sizeof(tag_slot_config_t) == 132);
    hf_compact_card_t card = {.uid_size = 4, .uid = {4, 3, 2, 1}};
    for (unsigned i = 0; i < 3; i++) {
        card.type = i == 1 ? TAG_TYPE_NTAG_216 : TAG_TYPE_MIFARE_4096;
        card.payload_size = hf_compact_memory_size(card.type);
        memset(card.payload, 0x42 + i, card.payload_size);
        card.config[0] = i == 1 ? 0x15 : i;
        card.config[1] = i == 1 ? 0 : 0x1f;
        card.nonce[3] = 0x80 + i;
        legacy_lengths[i] = hf_compact_encode(&card, legacy_cards[i], sizeof(legacy_cards[i]));
        assert(legacy_lengths[i]);
    }
    slotConfig.version = 10;
    slotConfig.active_slot = 4;
    slotConfig.slots[0].color_hf = 123;
    slotConfig.slots[3].enabled_lf = true;
    slotConfig.slots[3].tag_lf = TAG_TYPE_EM410X;
    slotConfig.color_from_card_hf = 1;
    slotConfig.color_from_card_lf = 8;
    uint8_t header[68];
    memcpy(header, &slotConfig, sizeof(header));
    tag_emulation_migrate_slot_config_v10_to_v11();
    assert(slotConfig.version == 11);
    assert(memcmp(header + 1, (uint8_t *)&slotConfig + 1, sizeof(header) - 1) == 0);
    assert(!slotConfig.hf_settings[3].present);
    hf_slot_settings_t *shared = &slotConfig.hf_settings[0];
    assert(shared->present == (HF_SLOT_MF1 | HF_SLOT_MF0));
    assert(shared->mf1_mode == 2 && shared->mf1_flags == 0x1f && shared->nonce[3] == 0x82);
    assert(shared->mf0_flags == 0x15);
    assert(slotConfig.active_slot == 4 && slotConfig.slots[0].color_hf == 123);

    uint16_t length = sizeof(input);
    assert(read_legacy(0x1100, 16, TAG_TYPE_MIFARE_4096, &length, input));
    apply_hf_settings(0, TAG_TYPE_MIFARE_4096, input);
    nfc_tag_mf1_information_t *mf1 = (void *)input;
    assert(mf1->config.mode_block_write == 2 && mf1->config.detection_enable);
    assert(nfc_tag_mf1_read_static_nonce_from_buffer(TAG_TYPE_MIFARE_4096, input) == 0x82);
    assert(mf1->memory[255][15] == 0x42);
    length = sizeof(output);
    assert(read_legacy(0x1100, 17, TAG_TYPE_NTAG_216, &length, output));
    apply_hf_settings(0, TAG_TYPE_NTAG_216, output);
    nfc_tag_mf0_ntag_information_t *mf0 = (void *)output;
    assert(mf0->config.mode_uid_magic && mf0->config.detection_enable && mf0->config.mode_block_write == 2);
    assert(mf0->memory[0][0] == 0x43);
    length = nfc_tag_mf1_get_fds_save_size(TAG_TYPE_MIFARE_4096);
    shared->mf1_mode = 1;
    apply_hf_settings(0, TAG_TYPE_MIFARE_4096, input);
    assert(mf1->config.mode_block_write == 1 && shared->mf0_flags == 0x15);
    assert(hf_storage_write_card(0x1100, 16, TAG_TYPE_MIFARE_4096, length, input) == NRF_SUCCESS);
    assert(hf_compact_decode(stored, stored_length, &card));
    assert(card.config[0] == 0 && card.config[1] == 32 && card.nonce[3] == 0);
    assert(card.payload[4095] == 0x42);

    // A failed upload cannot seed slot settings or change the retry bytes.
    settings = (hf_slot_settings_t){0};
    write_error = 123;
    assert(hf_storage_write_profile(0, 18, legacy_cards[2], legacy_lengths[2]) == 123);
    assert(!settings.present);
    write_error = 0;
    assert(hf_storage_write_profile(0, 18, legacy_cards[2], legacy_lengths[2]) == NRF_SUCCESS);
    assert(settings.mf1_mode == 2 && settings.nonce[3] == 0x82);
    assert(hf_storage_write_profile(0, 16, legacy_cards[0], legacy_lengths[0]) == NRF_SUCCESS);
    assert(settings.mf1_mode == 2 && settings.nonce[3] == 0x82);
    assert(hf_storage_write_profile(0, 17, legacy_cards[1], legacy_lengths[1]) == NRF_SUCCESS);
    assert(settings.mf0_flags == 0x15);
    assert(hf_compact_decode(stored, stored_length, &card));
    assert(card.config[0] == 0 && card.payload[0] == 0x43);
    assert(hf_compact_decode(legacy_cards[1], legacy_lengths[1], &card));
    assert(card.config[0] == 0x15);
}

int main(void) {
    const tag_specific_type_t types[] = {1000, 1001, 1002, 1003, 1100, 1101, 1102, 1103, 1104, 1105, 1106, 1107, 1108, 3000, 3001};
    for (unsigned i = 0; i < sizeof(types) / sizeof(types[0]); i++) {
        tag_specific_type_t type = types[i];
        memset(input, 0, sizeof(input));
        nfc_tag_14a_coll_res_entity_t *identity = (void *)input;
        identity->size = 7;
        memset(identity->uid, 17, 7);
        identity->ats.length = 255;
        memset(identity->ats.data, 34, 255);
        uint16_t size;
        if (type < 1100) {
            nfc_tag_mf1_information_t *info = (void *)input;
            info->config.prng_type = 2;
            info->config.mode_gen2_magic = 1;
            info->config.reserved2 = 153;
            info->config.reserved3 = 167;
            memset(info->memory, 51, hf_compact_memory_size(type));
            nfc_tag_mf1_write_static_nonce_to_buffer(type, input, 0x11223344);
            size = nfc_tag_mf1_get_fds_save_size(type);
        } else if (type < 3000) {
            nfc_tag_mf0_ntag_information_t *info = (void *)input;
            info->config.mode_uid_magic = 1;
            info->config.detection_enable = 1;
            info->config.reserved1 = 7;
            info->config.reserved2 = 153;
            info->config.reserved3 = 167;
            memset(info->memory, 68, hf_compact_memory_size(type));
            size = nfc_tag_mf0_ntag_get_fds_save_size(type);
        } else if (type == 3000) {
            nfc_tag_14a_4_information_t *info = (void *)input;
            info->static_resp_count = 12;
            for (unsigned n = 0; n < 12; n++) {
                info->static_resp[n].cmd_len = 16;
                info->static_resp[n].resp_len = 253;
                memset(info->static_resp[n].cmd, 85, 16);
                memset(info->static_resp[n].resp, 102, 253);
            }
            size = sizeof(*info);
        } else {
            nfc_tag_seos_information_t *info = (void *)input;
            info->data_len = 255;
            info->oid_len = 32;
            info->data_tag_len = 2;
            info->diversifier_len = 16;
            memset(info->data, 119, 255);
            memset(info->oid, 136, 32);
            memset(info->data_tag, 153, 2);
            memset(info->diversifier, 170, 16);
            memset(info->authkey, 187, 16);
            memset(info->privenc, 204, 16);
            memset(info->privmac, 221, 16);
            info->hash_alg = 1;
            info->encr_alg = 2;
            size = sizeof(*info);
        }
        roundtrip(type, size);
        // Old raw structures still load, retaining zero-filled extensions.
        memcpy(stored, input, size);
        stored_length = (size + 3) & ~3;
        memset(stored + size, 0, stored_length - size);
        uint16_t capacity = sizeof(output);
        assert(hf_storage_read(0x1100, 2, type, &capacity, output));
        assert(memcmp(input, output, size) == 0);
        assert(!hf_storage_is_compact(0x1100, 2));
        assert(opened == 0);
    }
    test_settings_migration();
    puts("HF compact storage ABI and failure checks passed");
    return 0;
}
