#include "hf_compact_storage.h"
#include "hf_compact_record.h"
#include "nfc_mf1.h"
#include "nfc_mf0_ntag.h"
#include "nfc_14a_4.h"
#include "nfc_seos.h"
#include <assert.h>
#include <stddef.h>
#include <string.h>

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
    puts("HF compact storage ABI and failure checks passed");
    return 0;
}
