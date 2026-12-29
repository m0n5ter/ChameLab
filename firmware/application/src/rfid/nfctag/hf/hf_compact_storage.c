#include "hf_compact_storage.h"
#include "hf_compact_record.h"
#include "hf_slot_settings.h"
#include "nfc_mf1.h"
#include "nfc_mf0_ntag.h"
#include "nfc_14a_4.h"
#include "nfc_seos.h"
#include <stddef.h>
#include <string.h>

// Main-loop-only storage scratch. FDS writes complete before these are reused.
static hf_compact_card_t m_card;
static uint8_t m_encoded[HF_COMPACT_MAX_RECORD] ALIGN_U32;

static bool classic(tag_specific_type_t type) {
    return type >= TAG_TYPE_MIFARE_Mini && type <= TAG_TYPE_MIFARE_4096;
}

static uint16_t raw_size(tag_specific_type_t type) {
    if (classic(type)) return nfc_tag_mf1_get_fds_save_size(type);
    if (type >= TAG_TYPE_NTAG_213 && type <= TAG_TYPE_NTAG_212) return nfc_tag_mf0_ntag_get_fds_save_size(type);
    if (type == TAG_TYPE_HF14A_4) return sizeof(nfc_tag_14a_4_information_t);
    if (type == TAG_TYPE_SEOS) return sizeof(nfc_tag_seos_information_t);
    return 0;
}

static void pack_identity(const nfc_tag_14a_coll_res_entity_t *identity) {
    m_card.uid_size = identity->size;
    memcpy(m_card.uid, identity->uid, sizeof(m_card.uid));
    memcpy(m_card.atqa, identity->atqa, 2);
    m_card.sak = identity->sak[0];
    m_card.ats_size = identity->ats.length;
    memcpy(m_card.ats, identity->ats.data, m_card.ats_size);
}

static void unpack_identity(nfc_tag_14a_coll_res_entity_t *identity) {
    identity->size = m_card.uid_size;
    memcpy(identity->uid, m_card.uid, sizeof(m_card.uid));
    memcpy(identity->atqa, m_card.atqa, 2);
    identity->sak[0] = m_card.sak;
    identity->ats.length = m_card.ats_size;
    memcpy(identity->ats.data, m_card.ats, m_card.ats_size);
}

static bool pack_raw(tag_specific_type_t type, const uint8_t *buffer, uint16_t length) {
    if (!raw_size(type) || length < raw_size(type)) return false;
    memset(&m_card, 0, sizeof(m_card));
    m_card.type = type;
    pack_identity((const nfc_tag_14a_coll_res_entity_t *)buffer);
    uint16_t memory_size = hf_compact_memory_size(type);
    if (classic(type)) {
        const nfc_tag_mf1_information_t *info = (const void *)buffer;
        const nfc_tag_mf1_configure_t *config = &info->config;
        if (config->legacy_shifted_nonce) return false;
        m_card.config[0] = config->mode_block_write;
        m_card.config[1] = config->use_mf1_coll_res | config->mode_gen1a_magic << 1 |
            config->detection_enable << 2 | config->mode_gen2_magic << 3 |
            config->field_off_do_reset << 4 | config->prng_type << 5;
        m_card.config[2] = config->reserved2;
        m_card.config[3] = config->reserved3;
        uint32_t nonce = nfc_tag_mf1_read_static_nonce_from_buffer(type, buffer);
        for (unsigned i = 0; i < 4; i++) m_card.nonce[i] = nonce >> (24 - i * 8);
        memcpy(m_card.payload, info->memory, memory_size);
        m_card.payload_size = memory_size;
    } else if (memory_size) {
        const nfc_tag_mf0_ntag_information_t *info = (const void *)buffer;
        m_card.config[0] = info->config.mode_uid_magic | info->config.mode_block_write << 1 |
            info->config.detection_enable << 4 | info->config.reserved1 << 5;
        m_card.config[1] = info->config.reserved2;
        m_card.config[2] = info->config.reserved3;
        memcpy(m_card.payload, info->memory, memory_size);
        m_card.payload_size = memory_size;
    } else if (type == TAG_TYPE_HF14A_4) {
        const nfc_tag_14a_4_information_t *info = (const void *)buffer;
        if (info->static_resp_count > NFC_14A_4_MAX_STATIC_RESPONSES) return false;
        size_t offset = 0;
        m_card.payload[offset++] = info->static_resp_count;
        for (unsigned i = 0; i < info->static_resp_count; i++) {
            const nfc_tag_14a_4_static_response_t *entry = &info->static_resp[i];
            if (entry->cmd_len > NFC_14A_4_MAX_STATIC_CMD_LEN || entry->resp_len > NFC_14A_4_MAX_STATIC_RESP_LEN) return false;
            m_card.payload[offset++] = entry->cmd_len;
            memcpy(m_card.payload + offset, entry->cmd, entry->cmd_len);
            offset += entry->cmd_len;
            m_card.payload[offset++] = entry->resp_len;
            memcpy(m_card.payload + offset, entry->resp, entry->resp_len);
            offset += entry->resp_len;
        }
        m_card.payload_size = offset;
    } else if (type == TAG_TYPE_SEOS) {
        const nfc_tag_seos_information_t *info = (const void *)buffer;
        if (info->oid_len > sizeof(info->oid) || info->data_tag_len > sizeof(info->data_tag) ||
                info->diversifier_len > sizeof(info->diversifier)) return false;
        const uint8_t *fields[] = {info->data, info->oid, info->data_tag, info->diversifier};
        const uint8_t sizes[] = {info->data_len, info->oid_len, info->data_tag_len, info->diversifier_len};
        size_t offset = 0;
        for (unsigned i = 0; i < 4; i++) {
            m_card.payload[offset++] = sizes[i];
            memcpy(m_card.payload + offset, fields[i], sizes[i]);
            offset += sizes[i];
        }
        m_card.payload[offset++] = info->hash_alg;
        m_card.payload[offset++] = info->encr_alg;
        memcpy(m_card.payload + offset, info->authkey, 16);
        memcpy(m_card.payload + offset + 16, info->privenc, 16);
        memcpy(m_card.payload + offset + 32, info->privmac, 16);
        m_card.payload_size = offset + 48;
    }
    return true;
}

static bool unpack_raw(tag_specific_type_t type, uint8_t *buffer, uint16_t capacity) {
    uint16_t size = raw_size(type);
    if (!size || size > capacity || m_card.type != type) return false;
    memset(buffer, 0, capacity);
    unpack_identity((nfc_tag_14a_coll_res_entity_t *)buffer);
    if (classic(type)) {
        nfc_tag_mf1_information_t *info = (void *)buffer;
        nfc_tag_mf1_configure_t *config = &info->config;
        config->mode_block_write = m_card.config[0];
        config->use_mf1_coll_res = m_card.config[1] & 1;
        config->mode_gen1a_magic = (m_card.config[1] >> 1) & 1;
        config->detection_enable = (m_card.config[1] >> 2) & 1;
        config->mode_gen2_magic = (m_card.config[1] >> 3) & 1;
        config->field_off_do_reset = (m_card.config[1] >> 4) & 1;
        config->prng_type = (m_card.config[1] >> 5) & 3;
        config->reserved2 = m_card.config[2];
        config->reserved3 = m_card.config[3];
        memcpy(info->memory, m_card.payload, m_card.payload_size);
        uint32_t nonce = 0;
        for (unsigned i = 0; i < 4; i++) nonce = (nonce << 8) | m_card.nonce[i];
        nfc_tag_mf1_write_static_nonce_to_buffer(type, buffer, nonce);
    } else if (hf_compact_memory_size(type)) {
        nfc_tag_mf0_ntag_information_t *info = (void *)buffer;
        info->config.mode_uid_magic = m_card.config[0] & 1;
        info->config.mode_block_write = (m_card.config[0] >> 1) & 7;
        info->config.detection_enable = (m_card.config[0] >> 4) & 1;
        info->config.reserved1 = m_card.config[0] >> 5;
        info->config.reserved2 = m_card.config[1];
        info->config.reserved3 = m_card.config[2];
        memcpy(info->memory, m_card.payload, m_card.payload_size);
    } else if (type == TAG_TYPE_HF14A_4) {
        nfc_tag_14a_4_information_t *info = (void *)buffer;
        size_t offset = 0;
        info->static_resp_count = m_card.payload[offset++];
        for (unsigned i = 0; i < info->static_resp_count; i++) {
            nfc_tag_14a_4_static_response_t *entry = &info->static_resp[i];
            entry->cmd_len = m_card.payload[offset++];
            memcpy(entry->cmd, m_card.payload + offset, entry->cmd_len);
            offset += entry->cmd_len;
            entry->resp_len = m_card.payload[offset++];
            memcpy(entry->resp, m_card.payload + offset, entry->resp_len);
            offset += entry->resp_len;
        }
    } else if (type == TAG_TYPE_SEOS) {
        nfc_tag_seos_information_t *info = (void *)buffer;
        uint8_t *fields[] = {info->data, info->oid, info->data_tag, info->diversifier};
        uint8_t *sizes[] = {&info->data_len, &info->oid_len, &info->data_tag_len, &info->diversifier_len};
        size_t offset = 0;
        for (unsigned i = 0; i < 4; i++) {
            *sizes[i] = m_card.payload[offset++];
            memcpy(fields[i], m_card.payload + offset, *sizes[i]);
            offset += *sizes[i];
        }
        info->hash_alg = m_card.payload[offset++];
        info->encr_alg = m_card.payload[offset++];
        memcpy(info->authkey, m_card.payload + offset, 16);
        memcpy(info->privenc, m_card.payload + offset + 16, 16);
        memcpy(info->privmac, m_card.payload + offset + 32, 16);
    }
    return true;
}

bool hf_storage_read(uint16_t file_id, uint16_t key, tag_specific_type_t type,
                     uint16_t *length, uint8_t *buffer) {
    uint16_t capacity = *length;
    uint16_t stored_length = sizeof(m_encoded);
    *length = 0;
    if (!fds_read_sync(file_id, key, &stored_length, m_encoded)) return false;
    if (stored_length < 2 || m_encoded[0] != 200) {
        if (stored_length > capacity || stored_length < sizeof(nfc_tag_14a_coll_res_entity_t)) return false;
        memset(buffer, 0, capacity);
        memcpy(buffer, m_encoded, stored_length);
        *length = stored_length;
        return true;
    }
    if (!hf_compact_decode(m_encoded, stored_length, &m_card) || !unpack_raw(type, buffer, capacity)) {
        *length = 0;
        return false;
    }
    *length = raw_size(type);
    return true;
}

bool hf_storage_is_compact(uint16_t file_id, uint16_t key) {
    fds_find_token_t token = {0};
    fds_record_desc_t desc;
    fds_flash_record_t record;
    if (fds_record_find(file_id, key, &desc, &token) != NRF_SUCCESS ||
            fds_record_open(&desc, &record) != NRF_SUCCESS) return false;
    const uint8_t *data = record.p_data;
    bool compact = record.p_header->length_words > 0 && data[0] == 200 && data[1] == 1;
    ret_code_t result = fds_record_close(&desc);
    return result == NRF_SUCCESS && compact;
}

static ret_code_t write_raw(uint16_t file_id, uint16_t key, tag_specific_type_t type,
                            uint16_t length, const uint8_t *buffer, bool card_only) {
    if (!pack_raw(type, buffer, length)) return NRF_ERROR_INVALID_DATA;
    memset(m_encoded, 0, sizeof(m_encoded));
    size_t encoded_size = hf_compact_encode(&m_card, m_encoded, sizeof(m_encoded));
    if (!encoded_size) return NRF_ERROR_INVALID_DATA;
    if (card_only) {
        hf_slot_settings_t ignored = {0};
        hf_slot_extract_settings(&ignored, m_encoded);
    }
    return fds_write_sync_result(file_id, key, encoded_size, m_encoded);
}


ret_code_t hf_storage_write(uint16_t file_id, uint16_t key, tag_specific_type_t type,
                           uint16_t length, const uint8_t *buffer) {
    return write_raw(file_id, key, type, length, buffer, false);
}

ret_code_t hf_storage_write_card(uint16_t file_id, uint16_t key, tag_specific_type_t type,
                                uint16_t length, const uint8_t *buffer) {
    return write_raw(file_id, key, type, length, buffer, true);
}

ret_code_t hf_storage_write_profile(uint8_t slot, uint16_t key, const uint8_t *data, uint16_t length) {
    if (length > sizeof(m_encoded) || !hf_compact_decode(data, length, &m_card)) return NRF_ERROR_INVALID_DATA;
    // Keep the staging buffer intact for duplicate-chunk retries.
    memcpy(m_encoded, data, length);
    hf_slot_settings_t settings = *tag_emulation_hf_settings(slot);
    hf_slot_extract_settings(&settings, m_encoded);
    ret_code_t result = fds_write_sync_result(0x1100u + slot, key, length, m_encoded);
    if (result == NRF_SUCCESS && settings.present != tag_emulation_hf_settings(slot)->present)
        tag_emulation_set_hf_settings(slot, &settings);
    return result;
}
