#include "device_state.h"
#include "fds_util.h"
#include "sdk_config.h"
#include "profile_store.h"
#include "hf_compact_storage.h"
#include "hf_compact_record.h"
#include "bsp_time.h"
#include "bsp_delay.h"
#include "usb_main.h"
#include "rfid_main.h"
#include "rgb_marquee.h"
#include "ble_main.h"
#include "syssleep.h"
#include "hex_utils.h"
#include "data_cmd.h"
#include "app_cmd.h"
#include "app_status.h"
#include "battery_health.h"
#include "tag_persistence.h"
#include "nrf_pwr_mgmt.h"
#include "settings.h"
#include "delayed_reset.h"
#include "netdata.h"
#if defined(PROJECT_CHAMELEON_ULTRA)
#include "bsp_wdt.h"
#include "lf_reader_generic.h"
#include "lf_em4x05_data.h"
#include "lf_125khz_radio.h"
#include "rc522.h"
#include "hf14a_tcl.h"
#include "app_timer.h"
#include "mf1_crapto1.h"
#include "parity.h"
#endif
#include "nfc_14a.h"
/* Forward declarations for functions added to nfc_14a.c/h in this PR.
 * These are declared here to avoid build failure if nfc_14a.h is not yet
 * updated on the build system. */
extern void nfc_tag_14a_set_tx_sniff_cb(void (*cb)(const uint8_t *, uint16_t));
extern void nfc_tag_14a_clear_tx_sniff_cb(void);
extern void nfc_tag_14a_set_sniff_passive(bool passive);
#include "nfc_14a_4.h"

#define NRF_LOG_MODULE_NAME app_cmd
#include "nrf_log.h"
#include "nrf_log_ctrl.h"
#include "nrf_log_default_backends.h"
NRF_LOG_MODULE_REGISTER();


static uint16_t storage_write_status(ret_code_t result) {
    if (result == NRF_SUCCESS) return STATUS_SUCCESS;
    if (result == FDS_ERR_NO_SPACE_IN_FLASH) return STATUS_FLASH_FULL;
    if (result == NRF_ERROR_INVALID_STATE) return STATUS_STATE_CONFLICT;
    if (result == NRF_ERROR_BUSY) return STATUS_DEVICE_MODE_ERROR;
    if (result == NRF_ERROR_INVALID_PARAM || result == NRF_ERROR_INVALID_DATA) return STATUS_PAR_ERR;
    return STATUS_FLASH_WRITE_FAIL;
}

static uint16_t profile_u16(const uint8_t *data) { return (uint16_t)data[0] << 8 | data[1]; }
static uint32_t profile_u32(const uint8_t *data) { return (uint32_t)profile_u16(data) << 16 | profile_u16(data + 2); }

static data_frame_tx_t *before_profile_stage(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (g_is_tag_emulating) return data_frame_make(cmd, STATUS_DEVICE_MODE_ERROR, 0, NULL);
    return NULL;
}

static data_frame_tx_t *before_profile_write(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (g_is_tag_emulating) return data_frame_make(cmd, STATUS_DEVICE_MODE_ERROR, 0, NULL);
    if (get_device_mode() != DEVICE_MODE_READER) tag_emulation_sense_end();
    ret_code_t result = tag_emulation_save();
    if (result == NRF_SUCCESS) return NULL;
    if (get_device_mode() != DEVICE_MODE_READER) tag_emulation_sense_run();
    return data_frame_make(cmd, storage_write_status(result), 0, NULL);
}

static data_frame_tx_t *after_profile_write(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    bool is_intermediate_page = (cmd == DATA_CMD_HF_SET_SLOT_PROFILES || cmd == DATA_CMD_LF_SET_SLOT_PROFILES) &&
        length >= 12 && (profile_u16(data + 9) + data[11] < profile_u16(data + 5));
    if (!is_intermediate_page) {
        if (length && data[0] < 8) tag_emulation_invalidate_slot_hf_cache(data[0]);
        tag_emulation_load_data();
    }
    if (get_device_mode() != DEVICE_MODE_READER) tag_emulation_sense_run();
    if (!is_intermediate_page && length && data[0] < 8) device_state_slot_changed(data[0]);
    return NULL;
}

static uint8_t profile_wire_mode(bool stored, uint8_t mode) {
    if (!stored) return 0;
    if (mode == PROFILE_MODE_MANUAL) return PROFILE_MANUAL_MODE;
    return (uint8_t)(0x10u | (mode & 0x0Fu));
}

static profile_list_info_t profile_info_or_legacy(uint8_t slot, tag_sense_type_t sense) {
    profile_list_info_t info = {0};
    if (profile_list_info(slot, sense, &info)) return info;
    tag_slot_specific_type_t types;
    tag_emulation_get_specific_types_by_slot(slot, &types);
    tag_specific_type_t type = sense == TAG_SENSE_HF ? types.tag_hf : types.tag_lf;
    info.count = type == TAG_TYPE_UNDEFINED ? 0 : 1;
    info.mode = PROFILE_MODE_PER_FIELD;
    profile_default_timing(sense, &info.timing_primary, &info.timing_silence);
    return info;
}

static data_frame_tx_t *cmd_processor_get_profiles(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 4 || data[0] >= 8 || !data[3] || data[3] > PROFILE_PAGE_CARDS)
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint8_t slot = data[0];
    tag_sense_type_t sense = cmd == DATA_CMD_HF_GET_SLOT_PROFILES ? TAG_SENSE_HF : TAG_SENSE_LF;
    if (sense == TAG_SENSE_HF) {
        ret_code_t flush_res = tag_emulation_flush_slot_hf_cache();
        if (flush_res != NRF_SUCCESS) return data_frame_make(cmd, storage_write_status(flush_res), 0, NULL);
        if (slot == tag_emulation_get_slot() && !g_is_tag_emulating) {
            ret_code_t save_res = tag_emulation_save();
            if (save_res != NRF_SUCCESS) return data_frame_make(cmd, storage_write_status(save_res), 0, NULL);
        }
    }
    profile_list_info_t info = profile_info_or_legacy(slot, sense);
    profile_list_info_t stored_info;
    bool stored = profile_list_info(slot, sense, &stored_info);
    uint16_t start = profile_u16(data + 1);
    if (start > info.count) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint8_t count = MIN(info.count - start, data[3]);
    uint8_t out[12 + PROFILE_PAGE_CARDS * 22] = {0};
    num_to_bytes(info.revision, 4, out);
    num_to_bytes(info.count, 2, out + 4);
    num_to_bytes(info.selected, 2, out + 6);
    num_to_bytes(start, 2, out + 8);
    out[10] = profile_wire_mode(stored, info.mode);
    out[11] = count;
    for (unsigned i = 0; i < count; i++) {
        uint8_t *entry = out + 12 + i * 22;
        if (sense == TAG_SENSE_HF) {
            uint16_t key = 2;
            if (stored && !profile_hf_key(slot, start + i, &key)) return data_frame_make(cmd, STATUS_FLASH_READ_FAIL, 0, NULL);
            if (!hf_storage_is_compact(0x1100 + slot, key)) {
                if (g_is_tag_emulating) return data_frame_make(cmd, STATUS_DEVICE_MODE_ERROR, 0, NULL);
                ret_code_t conv = tag_emulation_ensure_hf_compact(slot, key);
                if (conv != NRF_SUCCESS) return data_frame_make(cmd, storage_write_status(conv), 0, NULL);
            }
            if (!profile_hf_summary(slot, key, entry)) return data_frame_make(cmd, STATUS_FLASH_READ_FAIL, 0, NULL);
        } else if (stored) {
            if (!profile_lf_entry(slot, start + i, entry)) return data_frame_make(cmd, STATUS_FLASH_READ_FAIL, 0, NULL);
        } else {
            // Legacy lists are exported by the existing LF commands. This fallback exposes their primary card.
            tag_slot_specific_type_t types;
            tag_emulation_get_specific_types_by_slot(slot, &types);
            num_to_bytes(types.tag_lf, 2, entry);
            uint8_t raw[LF_CYCLE_SIZE] ALIGN_U32 = {0};
            uint16_t size = sizeof(raw);
            if (slot == tag_emulation_get_slot()) {
                tag_data_buffer_t *buffer = get_buffer_by_tag_type(types.tag_lf);
                if (buffer != NULL && buffer->length <= sizeof(raw)) {
                    memcpy(raw, buffer->buffer, buffer->length);
                    size = buffer->length;
                } else if (!fds_read_sync(0x1100 + slot, 1, &size, raw)) {
                    return data_frame_make(cmd, STATUS_FLASH_READ_FAIL, 0, NULL);
                }
            } else if (!fds_read_sync(0x1100 + slot, 1, &size, raw)) {
                return data_frame_make(cmd, STATUS_FLASH_READ_FAIL, 0, NULL);
            }
            memcpy(entry + 2, raw, lf_tag_id_size(types.tag_lf));
            num_to_bytes(lf_cycle_freq(raw, size, 0), 4, entry + 18);
        }
    }
    return data_frame_make(cmd, STATUS_SUCCESS, 12 + count * 22, out);
}

static data_frame_tx_t *cmd_processor_set_profiles(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    tag_sense_type_t sense = cmd == DATA_CMD_HF_SET_SLOT_PROFILES ? TAG_SENSE_HF : TAG_SENSE_LF;
    if (length < 12 || data[0] >= 8 || length != 12 + data[11] * (sense == TAG_SENSE_HF ? 2 : 22))
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    ret_code_t result = profile_list_page(data[0], sense, profile_u32(data + 1), profile_u16(data + 5),
        profile_u16(data + 7), profile_u16(data + 9), data[11], data + 12);
    if (result == NRF_SUCCESS && data[0] == tag_emulation_get_slot() && rgb_slot_indicator_is_shown()) {
        light_up_by_slot();
    }
    return data_frame_make(cmd, storage_write_status(result), 0, NULL);
}

static data_frame_tx_t *cmd_processor_select_profile(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 7 || data[0] >= 8) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    tag_sense_type_t sense = cmd == DATA_CMD_HF_SELECT_PROFILE ? TAG_SENSE_HF : TAG_SENSE_LF;
    ret_code_t result = profile_list_select(data[0], sense, profile_u32(data + 1), profile_u16(data + 5));
    if (result == NRF_SUCCESS && data[0] == tag_emulation_get_slot() && rgb_slot_indicator_is_shown()) {
        light_up_by_slot();
    }
    return data_frame_make(cmd, storage_write_status(result), 0, NULL);
}

static data_frame_tx_t *cmd_processor_set_profile_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 8 || data[0] >= 8) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    tag_sense_type_t sense = cmd == DATA_CMD_HF_SET_PROFILE_MODE ? TAG_SENSE_HF : TAG_SENSE_LF;
    ret_code_t result = profile_list_set_mode(data[0], sense, profile_u32(data + 1), data[5], data[6], data[7]);
    return data_frame_make(cmd, storage_write_status(result), 0, NULL);
}

static data_frame_tx_t *cmd_processor_get_profile_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 || data[0] >= 8) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    tag_sense_type_t sense = cmd == DATA_CMD_HF_GET_PROFILE_MODE ? TAG_SENSE_HF : TAG_SENSE_LF;
    profile_list_info_t info = profile_info_or_legacy(data[0], sense);
    uint8_t out[7];
    out[0] = info.mode;
    out[1] = info.timing_primary;
    out[2] = info.timing_silence;
    num_to_bytes(info.revision, 4, out + 3);
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(out), out);
}

static data_frame_tx_t *cmd_processor_get_profile_meta(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 4 || data[0] >= 8 || !data[3] || data[3] > PROFILE_PAGE_CARDS)
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint8_t slot = data[0];
    tag_sense_type_t sense = cmd == DATA_CMD_HF_GET_PROFILE_META ? TAG_SENSE_HF : TAG_SENSE_LF;
    uint16_t start = profile_u16(data + 1);
    static uint8_t out[9 + PROFILE_META_PAGE_MAX];
    profile_list_info_t info = {0};
    uint16_t body_len = 0;
    uint8_t returned = 0;
    if (profile_list_info(slot, sense, &info)) {
        if (!profile_meta_page_read(slot, sense, start, data[3], out + 9, PROFILE_META_PAGE_MAX, &body_len, &returned, &info))
            return data_frame_make(cmd, start > info.count ? STATUS_PAR_ERR : STATUS_FLASH_READ_FAIL, 0, NULL);
    } else {
        info = profile_info_or_legacy(slot, sense);
        if (start > info.count) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
        returned = (uint8_t)MIN(info.count - start, data[3]);
        for (unsigned i = 0; i < returned; i++) {
            out[9 + body_len++] = 0;
            out[9 + body_len++] = 0;
        }
    }
    num_to_bytes(info.revision, 4, out);
    num_to_bytes(info.count, 2, out + 4);
    num_to_bytes(start, 2, out + 6);
    out[8] = returned;
    return data_frame_make(cmd, STATUS_SUCCESS, (uint16_t)(9 + body_len), out);
}

static data_frame_tx_t *cmd_processor_set_profile_meta(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 10 || data[0] >= 8) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    tag_sense_type_t sense = cmd == DATA_CMD_HF_SET_PROFILE_META ? TAG_SENSE_HF : TAG_SENSE_LF;
    ret_code_t result = profile_meta_page_write(data[0], sense, profile_u32(data + 1), profile_u16(data + 5),
        profile_u16(data + 7), data[9], data + 10, (uint16_t)(length - 10));
    if (result == NRF_SUCCESS && data[0] == tag_emulation_get_slot() && rgb_slot_indicator_is_shown()) {
        light_up_by_slot();
    }
    return data_frame_make(cmd, storage_write_status(result), 0, NULL);
}

static data_frame_tx_t *cmd_processor_profile_pos(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 || data[0] >= 8) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    tag_sense_type_t sense = cmd == DATA_CMD_HF_GET_PROFILE_POS ? TAG_SENSE_HF : TAG_SENSE_LF;
    profile_list_info_t info = profile_info_or_legacy(data[0], sense);
    uint16_t index = info.selected;
    bool emulating = data[0] == tag_emulation_get_slot() && g_is_tag_emulating;
    if (sense == TAG_SENSE_HF) {
        tag_emulation_get_hf_profile_pos(data[0], info.count, info.mode, info.selected, &index, &emulating);
    } else {
        lf_tag_get_profile_pos(data[0], info.count, info.mode, info.selected, &index, &emulating);
    }
    uint8_t out[9];
    num_to_bytes(index, 2, out); num_to_bytes(info.count, 2, out + 2);
    out[4] = emulating ? 1 : 0;
    num_to_bytes(info.revision, 4, out + 5);
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(out), out);
}

static data_frame_tx_t *cmd_processor_hf_profile_read(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 7 || data[0] >= 8 || profile_u16(data + 5) > NETDATA_MAX_DATA_LENGTH - 2)
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint8_t out[NETDATA_MAX_DATA_LENGTH];
    uint16_t total;
    uint16_t count = profile_u16(data + 5);
    if (!profile_hf_read_part(data[0], profile_u16(data + 1), profile_u16(data + 3), count, out + 2, &total))
        return data_frame_make(cmd, STATUS_FLASH_READ_FAIL, 0, NULL);
    num_to_bytes(total, 2, out);
    return data_frame_make(cmd, STATUS_SUCCESS, count + 2, out);
}

static data_frame_tx_t *cmd_processor_hf_profile_write(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length <= 7 || data[0] >= 8) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint16_t key = profile_u16(data + 1);
    ret_code_t result = profile_hf_upload(data[0], &key, profile_u16(data + 3), profile_u16(data + 5), length - 7, data + 7);
    uint8_t out[2];
    num_to_bytes(key, 2, out);
    return data_frame_make(cmd, storage_write_status(result), result == NRF_SUCCESS ? 2 : 0, out);
}

static data_frame_tx_t *cmd_processor_profiles_summary(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint8_t out[8 * 11] = {0};
    for (unsigned slot = 0; slot < 8; slot++) {
        profile_list_info_t info = profile_info_or_legacy(slot, TAG_SENSE_HF);
        uint16_t active_index = info.selected;
        bool emulating = false;
        tag_emulation_get_hf_profile_pos(slot, info.count, info.mode, info.selected, &active_index, &emulating);
        num_to_bytes(info.count, 2, out + slot * 11);
        out[slot * 11 + 2] = info.mode;
        out[slot * 11 + 3] = info.timing_primary;
        out[slot * 11 + 4] = info.timing_silence;
        num_to_bytes(active_index, 2, out + slot * 11 + 5);
        uint32_t bytes;
        if (!profile_storage_bytes(slot, TAG_SENSE_HF, &bytes)) return data_frame_make(cmd, STATUS_FLASH_READ_FAIL, 0, NULL);
        num_to_bytes(bytes, 4, out + slot * 11 + 7);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(out), out);
}

static data_frame_tx_t *cmd_processor_discard_profile_staging(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 2 || data[0] >= 8 || (data[1] != TAG_SENSE_HF && data[1] != TAG_SENSE_LF))
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    if (g_is_tag_emulating) return data_frame_make(cmd, STATUS_DEVICE_MODE_ERROR, 0, NULL);
    profile_discard_staging(data[0], data[1]);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static ret_code_t change_slot_auto(uint8_t slot_new) {
    uint8_t slot_now = tag_emulation_get_slot();
    device_mode_t mode = get_device_mode();
    ret_code_t result = tag_emulation_change_slot(slot_new, mode != DEVICE_MODE_READER);
    if (result != NRF_SUCCESS) return result;
    apply_slot_change(slot_now, slot_new);
    return NRF_SUCCESS;
}

static data_frame_tx_t *cmd_processor_get_app_version(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    struct {
        uint8_t version_major;
        uint8_t version_minor;
    } PACKED payload;
    payload.version_major = APP_FW_VER_MAJOR;
    payload.version_minor = APP_FW_VER_MINOR;
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(payload), (uint8_t *)&payload);
}


static data_frame_tx_t *cmd_processor_get_git_version(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    return data_frame_make(cmd, STATUS_SUCCESS, strlen(GIT_VERSION), (uint8_t *)GIT_VERSION);
}


static data_frame_tx_t *cmd_processor_get_device_model(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t resp_data = hw_get_device_type();
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(resp_data), &resp_data);
}


static data_frame_tx_t *cmd_processor_change_device_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if ((length != 1) || (data[0] > 1)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    if (data[0] == 1) {
#if defined(PROJECT_CHAMELEON_ULTRA)
        reader_mode_enter();
        return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
#else
        return data_frame_make(cmd, STATUS_NOT_IMPLEMENTED, 0, NULL);
#endif
    } else {
#if defined(PROJECT_CHAMELEON_ULTRA)
        tag_mode_enter();
#endif
        return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
    }
}

static data_frame_tx_t *cmd_processor_get_device_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t resp_data = (get_device_mode() == DEVICE_MODE_READER);
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(resp_data), &resp_data);
}

static data_frame_tx_t *cmd_processor_enter_bootloader(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    // restart to boot
#define BOOTLOADER_DFU_GPREGRET_MASK            (0xB0)
#define BOOTLOADER_DFU_START_BIT_MASK           (0x01)
#define BOOTLOADER_DFU_START    (BOOTLOADER_DFU_GPREGRET_MASK |         BOOTLOADER_DFU_START_BIT_MASK)
    APP_ERROR_CHECK(sd_power_gpregret_clr(0, 0xffffffff));
    APP_ERROR_CHECK(sd_power_gpregret_set(0, BOOTLOADER_DFU_START));
    nrf_pwr_mgmt_shutdown(NRF_PWR_MGMT_SHUTDOWN_GOTO_DFU);
    // Never into here...
    while (1) __NOP();
    // For the compiler to be happy...
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_get_device_chip_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    struct {
        uint32_t chip_HSW;
        uint32_t chip_LSW;
    } PACKED payload;
    payload.chip_LSW = U32HTONL(NRF_FICR->DEVICEID[0]);
    payload.chip_HSW = U32HTONL(NRF_FICR->DEVICEID[1]);
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(payload), (uint8_t *)&payload);
}

static data_frame_tx_t *cmd_processor_get_device_address(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    // The FICR value is a just a random number, with no knowledge
    // of the Bluetooth Specification requirements for random addresses.
    // So we need to set a Bluetooth LE random address as a static address.
    // See: https://github.com/zephyrproject-rtos/zephyr/blob/7b6b1328a0cb96fe313a5e2bfc57047471df236e/subsys/bluetooth/controller/hci/nordic/hci_vendor.c#L29

    struct {
        uint16_t device_address_HSW;
        uint32_t device_address_LSW;
    } PACKED payload;
    payload.device_address_LSW = U32HTONL(NRF_FICR->DEVICEADDR[0]);
    payload.device_address_HSW = U16HTONS(NRF_FICR->DEVICEADDR[1] | 0xC000);
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(payload), (uint8_t *)&payload);
}

static data_frame_tx_t *cmd_processor_save_settings(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    status = settings_save_config();
    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_reset_settings(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    settings_init_config();
    rgb_marquee_reset();
    rgb_marquee_refresh_brightness();
    status = settings_save_config();
    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_get_device_settings(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t settings[7 + BLE_PAIRING_KEY_LEN] = {};
    settings[0] = SETTINGS_CURRENT_VERSION; // current version
    settings[1] = settings_get_animation_config(); // animation mode
    settings[2] = settings_get_button_press_config('A'); // short A button press mode
    settings[3] = settings_get_button_press_config('B'); // short B button press mode
    settings[4] = settings_get_long_button_press_config('A'); // long A button press mode
    settings[5] = settings_get_long_button_press_config('B'); // long B button press mode
    settings[6] = settings_get_ble_pairing_enable(); // is device require pairing
    memcpy(settings + 7, settings_get_ble_connect_key(), BLE_PAIRING_KEY_LEN);
    return data_frame_make(cmd, STATUS_SUCCESS, 7 + BLE_PAIRING_KEY_LEN, settings);
}

static data_frame_tx_t *cmd_processor_set_animation_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if ((length != 1) || (data[0] >= SettingsAnimationModeMAX)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    settings_set_animation_config(data[0]);
    rgb_marquee_reset();
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_get_animation_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t animation_mode = settings_get_animation_config();
    return data_frame_make(cmd, STATUS_SUCCESS, 1, &animation_mode);
}

static data_frame_tx_t *cmd_processor_device_state(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length > 1 || (length == 1 && data[0] > 1)) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    if (length == 1) device_state_subscribe(data[0] != 0);
    uint8_t snapshot[DEVICE_STATE_SIZE];
    device_state_snapshot(snapshot);
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(snapshot), snapshot);
}

static data_frame_tx_t *cmd_processor_get_storage_stats(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 0) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);

    fds_storage_summary_t summary;
    if (!fds_get_storage_summary(!g_is_tag_emulating, &summary)) {
        return data_frame_make(cmd, STATUS_FLASH_READ_FAIL, 0, NULL);
    }

    uint8_t response[4 * (7 + 2 * TAG_MAX_SLOT_NUM)];
    num_to_bytes(summary.total_bytes, 4, response);
    num_to_bytes(summary.page_usable_bytes, 4, response + 4);
    num_to_bytes(summary.used_bytes, 4, response + 8);
    num_to_bytes(summary.dirty_bytes, 4, response + 12);
    num_to_bytes(summary.free_after_gc_bytes, 4, response + 16);
    num_to_bytes(summary.largest_contig_bytes, 4, response + 20);
    for (uint8_t slot = 0; slot < TAG_MAX_SLOT_NUM; slot++) {
        uint32_t hf_bytes, lf_bytes;
        if (!profile_storage_bytes(slot, TAG_SENSE_HF, &hf_bytes) ||
                !profile_storage_bytes(slot, TAG_SENSE_LF, &lf_bytes)) {
            return data_frame_make(cmd, STATUS_FLASH_READ_FAIL, 0, NULL);
        }
        num_to_bytes(hf_bytes, 4, response + 24 + slot * 4);
        num_to_bytes(lf_bytes, 4, response + 24 + (TAG_MAX_SLOT_NUM + slot) * 4);
    }
    // Appended to the six aggregate fields and both slot arrays.
    num_to_bytes(summary.reserved_bytes, 4, response + sizeof(response) - 4);
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(response), response);
}

static data_frame_tx_t *cmd_processor_get_battery_info(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    battery_level_measure_now();
    struct {
        uint16_t voltage;
        uint8_t percent;
    } PACKED payload;
    payload.voltage = U16HTONS(batt_lvl_in_milli_volts);
    payload.percent = percentage_batt_lvl;
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(payload), (uint8_t *)&payload);
}

static data_frame_tx_t *cmd_processor_get_battery_info_ex(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    battery_level_measure_now();
    struct {
        uint16_t voltage;
        uint8_t percent;
        uint8_t condition;
    } PACKED payload;
    // The condition field is a compact hint derived from estimated remaining capacity.
    payload.voltage = U16HTONS(batt_lvl_in_milli_volts);
    payload.percent = percentage_batt_lvl;
    payload.condition = battery_health_to_code(
        battery_health_from_measurement(batt_lvl_in_milli_volts, percentage_batt_lvl));
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(payload), (uint8_t *)&payload);
}

static data_frame_tx_t *cmd_processor_get_button_press_config(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if ((length != 1) || (!is_settings_button_type_valid(data[0]))) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint8_t button_press_config = settings_get_button_press_config(data[0]);
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(button_press_config), &button_press_config);
}

static data_frame_tx_t *cmd_processor_set_button_press_config(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if ((length != 2) || (!is_settings_button_type_valid(data[0]))) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    settings_set_button_press_config(data[0], data[1]);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_get_long_button_press_config(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if ((length != 1) || (!is_settings_button_type_valid(data[0]))) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint8_t button_press_config = settings_get_long_button_press_config(data[0]);
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(button_press_config), &button_press_config);
}

static data_frame_tx_t *cmd_processor_set_long_button_press_config(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if ((length != 2) || (!is_settings_button_type_valid(data[0]))) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    settings_set_long_button_press_config(data[0], data[1]);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_get_sleep_timeout(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t seconds = settings_get_sleep_timeout() / 1000U;
    return data_frame_make(cmd, STATUS_SUCCESS, 1, &seconds);
}

static data_frame_tx_t *cmd_processor_set_sleep_timeout(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 || data[0] < SETTINGS_SLEEP_TIMEOUT_MIN_S || data[0] > SETTINGS_SLEEP_TIMEOUT_MAX_S) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    settings_set_sleep_timeout(data[0]);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_get_ble_pairing_enable(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t is_enable = settings_get_ble_pairing_enable();
    return data_frame_make(cmd, STATUS_SUCCESS, 1, &is_enable);
}

static data_frame_tx_t *cmd_processor_set_ble_pairing_enable(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 && data[0] > 1) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    settings_set_ble_pairing_enable(data[0]);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_get_long_press_threshold(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    // Ignore unused parameters
    (void)status;
    (void)length;
    (void)data;

    uint16_t duration = settings_get_long_press_threshold();
    uint8_t resp_data[2];
    // Pack as big-endian (network byte order)
    resp_data[0] = (uint8_t)(duration >> 8);
    resp_data[1] = (uint8_t)(duration & 0xFF);
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(resp_data), resp_data);
}

static data_frame_tx_t *cmd_processor_set_long_press_threshold(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 2) { // Check for 2 bytes
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    // Unpack uint16_t from data (assuming big-endian/network byte order)
    uint16_t duration = ((uint16_t)data[0] << 8) | data[1];
    settings_set_long_press_threshold(duration);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_get_button_wake_lock(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    (void)status;
    (void)length;
    (void)data;
    uint8_t enabled = settings_get_button_wake_lock() ? 1 : 0;
    return data_frame_make(cmd, STATUS_SUCCESS, 1, &enabled);
}

static data_frame_tx_t *cmd_processor_set_button_wake_lock(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    (void)status;
    if (length != 1 || data[0] > 1) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    settings_set_button_wake_lock(data[0] != 0);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_get_led_brightness(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    (void)status;
    (void)length;
    (void)data;
    uint8_t brightness = settings_get_led_brightness();
    return data_frame_make(cmd, STATUS_SUCCESS, 1, &brightness);
}

static data_frame_tx_t *cmd_processor_set_led_brightness(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    (void)status;
    if (length != 1 || data[0] > SETTINGS_LED_BRIGHTNESS_MAX) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    settings_set_led_brightness(data[0]);
    rgb_marquee_refresh_brightness();
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

#if defined(PROJECT_CHAMELEON_ULTRA)

static data_frame_tx_t *cmd_processor_hf14a_scan(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    picc_14a_tag_t taginfo;
    status = pcd_14a_reader_scan_auto(&taginfo);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    // uidlen[1]|uid[uidlen]|atqa[2]|sak[1]|atslen[1]|ats[atslen]
    // dynamic length, so no struct
    uint8_t payload[1 + sizeof(taginfo.uid) + sizeof(taginfo.atqa) + sizeof(taginfo.sak) + 1 + 254];
    uint16_t offset = 0;
    payload[offset++] = taginfo.uid_len;
    memcpy(&payload[offset], taginfo.uid, taginfo.uid_len);
    offset += taginfo.uid_len;
    memcpy(&payload[offset], taginfo.atqa, sizeof(taginfo.atqa));
    offset += sizeof(taginfo.atqa);
    payload[offset++] = taginfo.sak;
    payload[offset++] = taginfo.ats_len;
    memcpy(&payload[offset], taginfo.ats, taginfo.ats_len);
    offset += taginfo.ats_len;
    return data_frame_make(cmd, STATUS_HF_TAG_OK, offset, payload);
}

static data_frame_tx_t *cmd_processor_mf1_detect_support(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    status = check_std_mifare_nt_support();
    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf1_detect_prng(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t type;
    status = check_prng_type((mf1_prng_type_t *)&type);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    return data_frame_make(cmd, STATUS_HF_TAG_OK, sizeof(type), &type);
}

// We have a reusable payload structure.
typedef struct {
    uint8_t type_known;
    uint8_t block_known;
    uint8_t key_known[6];
    uint8_t type_target;
    uint8_t block_target;
} PACKED nested_common_payload_t;

static data_frame_tx_t *cmd_processor_mf1_static_nested_acquire(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    mf1_static_nested_core_t sncs;
    if (length != sizeof(nested_common_payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    nested_common_payload_t *payload = (nested_common_payload_t *)data;
    status = static_nested_recover_key(bytes_to_num(payload->key_known, 6), payload->block_known, payload->type_known, payload->block_target, payload->type_target, &sncs);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    // mf1_static_nested_core_t is PACKED and comprises only bytes so we can use it directly
    return data_frame_make(cmd, STATUS_HF_TAG_OK, sizeof(sncs), (uint8_t *)(&sncs));
}

static data_frame_tx_t *cmd_processor_mf1_darkside_acquire(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 4) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    struct {
        uint8_t darkside_status;
        // DarksideCore_t is PACKED and comprises only bytes so we can use it directly
        DarksideCore_t dc;
    } PACKED payload;
    status = darkside_recover_key(data[1], data[0], data[2], data[3], &payload.dc, (mf1_darkside_status_t *)&payload.darkside_status);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    if (payload.darkside_status != DARKSIDE_OK) {
        return data_frame_make(cmd, STATUS_HF_TAG_OK, sizeof(payload.darkside_status), &payload.darkside_status);
    }
    return data_frame_make(cmd, STATUS_HF_TAG_OK, sizeof(payload), (uint8_t *)&payload);
}

static data_frame_tx_t *cmd_processor_mf1_detect_nt_dist(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t type_known;
        uint8_t block_known;
        uint8_t key_known[6];
    } PACKED payload_t;
    if (length != sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    struct {
        uint8_t uid[4];
        uint32_t distance;
    } PACKED payload_resp;

    payload_t *payload = (payload_t *)data;
    uint32_t distance;
    status = nested_distance_detect(payload->block_known, payload->type_known, payload->key_known, payload_resp.uid, &distance);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    payload_resp.distance = U32HTONL(distance);
    return data_frame_make(cmd, STATUS_HF_TAG_OK, sizeof(payload_resp), (uint8_t *)&payload_resp);
}

static data_frame_tx_t *cmd_processor_mf1_nested_acquire(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    mf1_nested_core_t ncs[SETS_NR];
    if (length != sizeof(nested_common_payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    nested_common_payload_t *payload = (nested_common_payload_t *)data;
    status = nested_recover_key(bytes_to_num(payload->key_known, 6), payload->block_known, payload->type_known, payload->block_target, payload->type_target, ncs);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    // mf1_nested_core_t is PACKED and comprises only bytes so we can use it directly
    return data_frame_make(cmd, STATUS_HF_TAG_OK, sizeof(ncs), (uint8_t *)(&ncs));
}

static data_frame_tx_t *cmd_processor_mf1_enc_nested_acquire(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t key[6];
        uint8_t sector_count;
        uint8_t starting_sector;
    } PACKED payload_t;

    if (length != sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    payload_t *payload = (payload_t *)data;

    if (payload->sector_count == 0 || payload->sector_count > 40 || payload->starting_sector >= payload->sector_count) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    uint64_t ui64Key = bytes_to_num(payload->key, 6);
    uint8_t sector_data[40][sizeof(mf1_static_nonce_sector_t)] = {{0}};
    uint8_t sectors_acquired = 0;
    uint32_t cuid = 0;

    status = mf1_static_encrypted_nonces_acquire(ui64Key, payload->sector_count, payload->starting_sector, sector_data, &sectors_acquired, &cuid);

    uint8_t response_data[sizeof(uint32_t) + sectors_acquired * sizeof(mf1_static_nonce_sector_t)];
    num_to_bytes(cuid, 4, response_data);
    // The collector indexes records by physical sector, not by response position.
    // A request for sector 32 must not send the untouched sector-zero buffer.
    memcpy(response_data + sizeof(uint32_t), sector_data[payload->starting_sector], sectors_acquired * sizeof(mf1_static_nonce_sector_t));

    return data_frame_make(cmd, status, sectors_acquired * sizeof(mf1_static_nonce_sector_t) + sizeof(uint32_t), response_data);
}

static data_frame_tx_t *cmd_processor_mf1_enc_nested_with_key(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    /* key[6], sector_count, starting_sector, known_block, known_key_type */
    if (length != 10 || data[6] == 0 || data[6] > 40 || data[7] >= data[6] ||
        (data[9] != 0x60 && data[9] != 0x61)) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint8_t sectors[40][sizeof(mf1_static_nonce_sector_t)] = {{0}}, count = 0;
    uint32_t uid = 0;
    status = mf1_static_encrypted_nonces_with_key(bytes_to_num(data, 6), data[8], data[9], data[6], data[7], sectors, &count, &uid);
    uint8_t response[4 + count * sizeof(mf1_static_nonce_sector_t)];
    num_to_bytes(uid, 4, response);
    memcpy(response + 4, sectors[data[7]], count * sizeof(mf1_static_nonce_sector_t));
    return data_frame_make(cmd, status, sizeof(response), response);
}

static data_frame_tx_t *cmd_processor_mf1_auth_one_key_block(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t type;
        uint8_t block;
        uint8_t key[6];
    } PACKED payload_t;
    if (length != sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    payload_t *payload = (payload_t *)data;
    status = auth_key_use_522_hw(payload->block, payload->type, payload->key);
    pcd_14a_reader_mf1_unauth();
    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf1_check_keys_of_sectors(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 16 || (length - 10) % 6 != 0) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    // init
    mf1_toolbox_check_keys_of_sectors_in_t in = {
        .mask = *(mf1_toolbox_check_keys_of_sectors_mask_t *) &data[0],
        .keys_len = (length - 10) / 6,
        .keys = (mf1_key_t *) &data[10]
    };
    mf1_toolbox_check_keys_of_sectors_out_t out;
    status = mf1_toolbox_check_keys_of_sectors(&in, &out);

    return data_frame_make(cmd, status, sizeof(out), (uint8_t *)&out);
}

static data_frame_tx_t *cmd_processor_mf1_check_keys_on_block(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 9 || data[2] * 6 + 3 != length) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    mf1_toolbox_check_keys_on_block_in_t in = {
        .block = data[0],
        .key_type = data[1],
        .keys_len = data[2],
        .keys = (mf1_key_t *) &data[3]
    };

    mf1_toolbox_check_keys_on_block_out_t out;
    status = mf1_toolbox_check_keys_on_block(&in, &out);

    return data_frame_make(cmd, status, sizeof(out), (uint8_t *)&out);
}

static data_frame_tx_t *cmd_processor_mf1_hardnested_nonces_acquire(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t slow;
        uint8_t type_known;
        uint8_t block_known;
        uint8_t key_known[6];
        uint8_t type_target;
        uint8_t block_target;
    } PACKED payload_t;
    if (length != sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    payload_t *payload = (payload_t *)data;

    // It is enough to collect 110 nonces at a time. The total transmitted data payload is 495 + 1 bytes
    // Then, the total length can be controlled within 4096, so that when encountering a BLE host that supports large packets, one communication can be completed.
    // There is no need to send or receive packets in separate packets, which improves communication speed.
    uint8_t nonces[500] = { 0x00 };
    if (length < 11) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    status = mf1_hardnested_nonces_acquire(
                 payload->slow,
                 payload->block_known,
                 payload->type_known,
                 bytes_to_num(payload->key_known, 6),
                 payload->block_target,
                 payload->type_target,
                 nonces + 1,
                 sizeof(nonces) - 1,         // The upper limit of the buffer size. Here we take out the first byte to mark the number of collections.
                 &nonces[0]                  // The number of random numbers collected above
             );
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    return data_frame_make(cmd, status, nonces[0] * 4.5, (uint8_t *)(nonces + 1));
}

static data_frame_tx_t *cmd_processor_mf1_read_one_block(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t type;
        uint8_t block;
        uint8_t key[6];
    } PACKED payload_t;
    if (length != sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    payload_t *payload = (payload_t *)data;
    uint8_t block[16] = { 0x00 };
    status = auth_key_use_522_hw(payload->block, payload->type, payload->key);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    status = pcd_14a_reader_mf1_read(payload->block, block);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    return data_frame_make(cmd, status, sizeof(block), block);
}

static data_frame_tx_t *cmd_processor_mf1_write_one_block(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t type;
        uint8_t block;
        uint8_t key[6];
        uint8_t block_data[16];
    } PACKED payload_t;
    if (length != sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    payload_t *payload = (payload_t *)data;
    status = auth_key_use_522_hw(payload->block, payload->type, payload->key);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    status = pcd_14a_reader_mf1_write(payload->block, payload->block_data);
    return data_frame_make(cmd, status, 0, NULL);
}

#define MF0_ULC_READ_MAX_PAGES 48

static data_frame_tx_t *cmd_processor_mf0_ulc_auth(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t key[16];
    } PACKED payload_t;
    if (length != sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    payload_t *payload = (payload_t *)data;
    picc_14a_tag_t taginfo;
    status = pcd_14a_reader_scan_auto(&taginfo);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    status = pcd_14a_reader_mf0_ulc_auth(payload->key);
    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf0_ulc_read(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t key[16];
        uint8_t page;
        uint8_t count;
    } PACKED payload_t;
    if (length != sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    payload_t *payload = (payload_t *)data;
    if (payload->count == 0 || payload->count > MF0_ULC_READ_MAX_PAGES) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    picc_14a_tag_t taginfo;
    status = pcd_14a_reader_scan_auto(&taginfo);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    status = pcd_14a_reader_mf0_ulc_auth(payload->key);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }

    uint8_t out[MF0_ULC_READ_MAX_PAGES * 4];
    uint16_t out_len = 0;
    for (uint8_t i = 0; i < payload->count;) {
        uint8_t block[16];
        status = pcd_14a_reader_mf1_read(payload->page + i, block);
        if (status != STATUS_HF_TAG_OK) {
            break;
        }
        uint8_t take = ((payload->count - i) < 4) ? (payload->count - i) : 4;
        memcpy(&out[out_len], block, (size_t)take * 4);
        out_len += (uint16_t)take * 4;
        i += take;
    }
    if (out_len == 0) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    return data_frame_make(cmd, STATUS_HF_TAG_OK, out_len, out);
}

static data_frame_tx_t *cmd_processor_mf0_ulc_write(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t key[16];
        uint8_t page;
        uint8_t page_data[4];
    } PACKED payload_t;
    if (length != sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    payload_t *payload = (payload_t *)data;
    picc_14a_tag_t taginfo;
    status = pcd_14a_reader_scan_auto(&taginfo);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    status = pcd_14a_reader_mf0_ulc_auth(payload->key);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    status = pcd_14a_reader_mf0_ult_write_page(payload->page, payload->page_data);
    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf0_ulc_set_key(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t old_key[16];
        uint8_t new_key[16];
    } PACKED payload_t;
    if (length != sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    payload_t *payload = (payload_t *)data;
    picc_14a_tag_t taginfo;
    status = pcd_14a_reader_scan_auto(&taginfo);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    status = pcd_14a_reader_mf0_ulc_auth(payload->old_key);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }

    uint8_t card[16];
    for (int i = 0; i < 8; i++) card[i] = payload->new_key[7 - i];
    for (int i = 0; i < 8; i++) card[8 + i] = payload->new_key[15 - i];

    for (uint8_t i = 0; i < 4; i++) {
        status = pcd_14a_reader_mf0_ult_write_page(0x2C + i, &card[i * 4]);
        if (status != STATUS_HF_TAG_OK) {
            return data_frame_make(cmd, status, 0, NULL);
        }
    }
    return data_frame_make(cmd, STATUS_HF_TAG_OK, 0, NULL);
}

#if defined(PROJECT_CHAMELEON_ULTRA)

static data_frame_tx_t *cmd_processor_hf14a_set_field_on(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    device_mode_t mode = get_device_mode();
    if (mode != DEVICE_MODE_READER) {
        return data_frame_make(cmd, STATUS_DEVICE_MODE_ERROR, 0, NULL);
    }

    // Reset and turn on the antenna
    pcd_14a_reader_reset();
    pcd_14a_reader_antenna_on();

    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_hf14a_set_field_off(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    device_mode_t mode = get_device_mode();
    if (mode != DEVICE_MODE_READER) {
        return data_frame_make(cmd, STATUS_DEVICE_MODE_ERROR, 0, NULL);
    }

    // Turn off the antenna
    pcd_14a_reader_antenna_off();

    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

#endif

static data_frame_tx_t *cmd_processor_hf14a_raw(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    // Response Buffer
    uint8_t resp[DEF_FIFO_LENGTH] = { 0x00 };
    uint16_t resp_length = 0;

    typedef struct {
        struct { // LSB -> MSB
            uint8_t reserved : 2;

            uint8_t check_response_crc : 1;
            uint8_t keep_rf_field : 1;
            uint8_t auto_select : 1;
            uint8_t append_crc : 1;
            uint8_t wait_response : 1;
            uint8_t activate_rf_field : 1;
        } options;

        // U16NTOHS
        uint16_t resp_timeout;
        uint16_t data_bitlength;

        uint8_t data_buffer[0]; // We can have a lot of data or no data. struct just to compute offsets with min options.
    } PACKED payload_t;
    payload_t *payload = (payload_t *)data;
    if (length < sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    NRF_LOG_INFO("activate_rf_field  = %d", payload->options.activate_rf_field);
    NRF_LOG_INFO("wait_response      = %d", payload->options.wait_response);
    NRF_LOG_INFO("append_crc         = %d", payload->options.append_crc);
    NRF_LOG_INFO("auto_select        = %d", payload->options.auto_select);
    NRF_LOG_INFO("keep_rf_field      = %d", payload->options.keep_rf_field);
    NRF_LOG_INFO("check_response_crc = %d", payload->options.check_response_crc);
    NRF_LOG_INFO("reserved           = %d", payload->options.reserved);

    status = pcd_14a_reader_raw_cmd(
                 payload->options.activate_rf_field,
                 payload->options.wait_response,
                 payload->options.append_crc,
                 payload->options.auto_select,
                 payload->options.keep_rf_field,
                 payload->options.check_response_crc,

                 U16NTOHS(payload->resp_timeout),

                 U16NTOHS(payload->data_bitlength),
                 payload->data_buffer,

                 resp,
                 &resp_length,
                 U8ARR_BIT_LEN(resp)
             );

    return data_frame_make(cmd, status, resp_length, resp);
}

static data_frame_tx_t *cmd_processor_hf14a_get_config(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    hf14a_config_t *hc = get_hf14a_config();
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(hf14a_config_t), (uint8_t *)hc);
}

static data_frame_tx_t *cmd_processor_hf14a_set_config(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != sizeof(hf14a_config_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    hf14a_config_t hc;
    memcpy(&hc, data, sizeof(hf14a_config_t));
    set_hf14a_config(&hc);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf1_manipulate_value_block(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t src_type;
        uint8_t src_block;
        uint8_t src_key[6];
        uint8_t operator;
        uint32_t operand;
        uint8_t dst_type;
        uint8_t dst_block;
        uint8_t dst_key[6];
    } PACKED payload_t;
    if (length != sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    payload_t *payload = (payload_t *)data;

    // scan tag
    picc_14a_tag_t taginfo;
    if (pcd_14a_reader_scan_auto(&taginfo) != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, STATUS_HF_TAG_NO, 0, NULL);
    }

    // auth src
    status = pcd_14a_reader_mf1_auth(&taginfo, payload->src_type, payload->src_block, payload->src_key);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }

    // value block operation
    status = pcd_14a_reader_mf1_manipulate_value_block(payload->operator, payload->src_block, (int32_t) U32NTOHL(payload->operand));
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }

    // auth dst if needed
    if (payload->src_block != payload->dst_block || payload->src_type != payload->dst_type) {
        status = pcd_14a_reader_mf1_auth(&taginfo, payload->dst_type, payload->dst_block, payload->dst_key);
        if (status != STATUS_HF_TAG_OK) {
            return data_frame_make(cmd, status, 0, NULL);
        }
    }

    // transfer value block
    status = pcd_14a_reader_mf1_transfer_value_block(payload->dst_block);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }

    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_lf_edge_capture(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    static uint16_t intervals[1024];
    if (length == 1 && data[0] >= 0x10 && data[0] < 0x1C) {
        size_t count = pac_copy_last_capture((uint8_t *)intervals,
            (data[0] - 0x10) * sizeof(intervals), sizeof(intervals));
        return data_frame_make(cmd, count ? STATUS_LF_TAG_OK : STATUS_LF_TAG_NO_FOUND,
                               count, (uint8_t *)intervals);
    }
    if (length == 1 && data[0] == 4) {
        extern uint32_t em410x_capture_diagnostics[8];
        uint32_t diagnostic[8];
        for (size_t i = 0; i < ARRAY_SIZE(diagnostic); i++)
            diagnostic[i] = U32HTONL(em410x_capture_diagnostics[i]);
        return data_frame_make(cmd, STATUS_LF_TAG_OK, sizeof(diagnostic), (uint8_t *)diagnostic);
    }
    if (length == 1 && (data[0] == 2 || data[0] == 3)) {
        em410x_copy_last_capture((uint8_t *)intervals, (data[0] - 2) * sizeof(intervals), sizeof(intervals));
        return data_frame_make(cmd, STATUS_LF_TAG_OK, sizeof(intervals), (uint8_t *)intervals);
    }
    if (length == 1 && data[0] == 1) {
        start_lf_125khz_radio();
        bool captured = lf_125khz_radio_capture_bits((uint8_t *)intervals, sizeof(intervals), 180);
        stop_lf_125khz_radio();
        if (!captured) {
            uint32_t diagnostic[] = {0x53504932, NRF_SPIM2->EVENTS_STARTED, NRF_SPIM2->EVENTS_END,
                NRF_SPIM2->EVENTS_STOPPED, NRF_SPIM2->RXD.AMOUNT, NRF_SPIM2->TXD.AMOUNT,
                NRF_SPIM2->RXD.MAXCNT, NRF_SPIM2->TXD.MAXCNT, NRF_SPIM2->FREQUENCY};
            for (size_t i = 0; i < ARRAY_SIZE(diagnostic); i++) diagnostic[i] = U32HTONL(diagnostic[i]);
            memcpy(intervals, diagnostic, sizeof(diagnostic));
        }
        return data_frame_make(cmd, captured ? STATUS_LF_TAG_OK : STATUS_LF_TAG_NO_FOUND,
                               sizeof(intervals), (uint8_t *)intervals);
    }
    if (length != 0) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    size_t count;
    bool captured = em410x_capture_intervals(intervals, 1024, 350, &count);
    if (!captured)
        return data_frame_make(cmd, STATUS_LF_TAG_NO_FOUND, 0, NULL);
    for (size_t i = 0; i < count; i++) intervals[i] = U16HTONS(intervals[i]);
    return data_frame_make(cmd, STATUS_LF_TAG_OK, count * sizeof(uint16_t), (uint8_t *)intervals);
}

static data_frame_tx_t *cmd_processor_em410x_scan(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t card_buffer[2 + LF_EM410X_ELECTRA_TAG_ID_SIZE] = {0x00};
    status = scan_em410x(card_buffer);
    if (status != STATUS_LF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }

    tag_specific_type_t tag_type = (card_buffer[0] << 8) | card_buffer[1];
    uint16_t id_size = (tag_type == TAG_TYPE_EM410X_ELECTRA) ? LF_EM410X_ELECTRA_TAG_ID_SIZE : LF_EM410X_TAG_ID_SIZE;

    return data_frame_make(cmd, STATUS_LF_TAG_OK, 2 + id_size, card_buffer);
}

static data_frame_tx_t *cmd_processor_em410x_write_to_t55xx(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t id[5];
        uint8_t new_key[4];
        uint8_t old_keys[4]; // we can have more than one... struct just to compute offsets with min 1 key
    } PACKED payload_t;
    payload_t *payload = (payload_t *)data;
    if (length < sizeof(payload_t) || (length - offsetof(payload_t, old_keys)) % sizeof(payload->old_keys) != 0) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    status = write_em410x_to_t55xx(payload->id, payload->new_key, payload->old_keys, (length - offsetof(payload_t, old_keys)) / sizeof(payload->old_keys));
    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_em410x_electra_write_to_t55xx(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t id[13];
        uint8_t new_key[4];
        uint8_t old_keys[4]; // we can have more than one... struct just to compute offsets with min 1 key
    } PACKED payload_t;
    payload_t *payload = (payload_t *)data;
    if (length < sizeof(payload_t) || (length - offsetof(payload_t, old_keys)) % sizeof(payload->old_keys) != 0) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    status = write_em410x_electra_to_t55xx(payload->id, payload->new_key, payload->old_keys, (length - offsetof(payload_t, old_keys)) / sizeof(payload->old_keys));
    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_hidprox_write_to_t55xx(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t id[13];
        uint8_t old_key[4];
        uint8_t new_keys[4]; // we can have more than one... struct just to compute offsets with min 1 key
    } PACKED payload_t;
    payload_t *payload = (payload_t *)data;
    if (length < sizeof(payload_t) || (length - offsetof(payload_t, new_keys)) % sizeof(payload->new_keys) != 0) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    uint8_t format = payload->id[0];
    uint32_t fc = bytes_to_num(payload->id + 1, 4);
    uint64_t cn = payload->id[5];
    cn = (cn << 32) | (bytes_to_num(payload->id + 6, 4));
    uint32_t il = payload->id[10];
    uint32_t oem = bytes_to_num(payload->id + 11, 2);
    status = write_hidprox_to_t55xx(format, fc, cn, il, oem, payload->old_key, payload->new_keys, (length - offsetof(payload_t, new_keys)) / sizeof(payload->new_keys));
    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_hidprox_scan(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t card_data[16] = {0x00};
    status = scan_hidprox(card_data, data[0]);
    if (status != STATUS_LF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    return data_frame_make(cmd, STATUS_LF_TAG_OK, sizeof(card_data), card_data);
}

static data_frame_tx_t *cmd_processor_ioprox_scan(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t card_data[16] = {0};
    uint8_t hint = (data != NULL) ? data[0] : 0;
    status = scan_ioprox(card_data, hint);
    if (status != STATUS_LF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }

    return data_frame_make(cmd, STATUS_LF_TAG_OK, sizeof(card_data), card_data);
}

static data_frame_tx_t *cmd_processor_ioprox_write_to_t55xx(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t card_data[16];  // ioprox_codec_t->data layout: version, facility code, card number, raw8
        uint8_t new_key[4];
        uint8_t old_keys[4];  // we can have more than one... struct just to compute offsets with min 1 key
    } PACKED payload_t;

    payload_t *payload = (payload_t *)data;

    // Validate packet length
    if (length < sizeof(payload_t) ||
            (length - offsetof(payload_t, old_keys)) % sizeof(payload->old_keys) != 0) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    uint8_t old_cnt = (length - offsetof(payload_t, old_keys)) / sizeof(payload->old_keys);

    // Pass card_data (including raw8 at index 4-11) directly to the T55xx writer.
    status = write_ioprox_to_t55xx(
                 payload->card_data,
                 payload->new_key,
                 payload->old_keys,
                 old_cnt
             );

    return data_frame_make(cmd, status, 0, NULL);
}



/**
 * @brief Decode raw8 data to structured ioProx format
 * @param raw8 Input 8 bytes
 * @param output 16 bytes ioprox_codec_t->data layout: version, facility code, card number, raw8
 * @return STATUS_SUCCESS on success
 */
static data_frame_tx_t *cmd_processor_ioprox_decode_raw(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 8) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);

    uint8_t output[16];
    uint8_t result = decode_ioprox_raw(data, output);

    if (result != STATUS_SUCCESS) {
        return data_frame_make(cmd, STATUS_CMD_ERR, 0, NULL);
    }

    return data_frame_make(cmd, STATUS_SUCCESS, 16, output);
}

/**
 * @brief Encode ioProx parameters to structured ioProx format
 * @param ver Version byte
 * @param fc Facility code byte
 * @param cn Card number (16-bit)
 * @param out 16 bytes ioprox_codec_t->data layout: version, facility code, card number, raw8
 * @return STATUS_SUCCESS on success
 */
static data_frame_tx_t *cmd_processor_ioprox_compose_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 4) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);

    uint8_t output[16];
    memset(output, 0, sizeof(output));
    uint8_t result = encode_ioprox_params(data[0], data[1], (data[2] << 8) | data[3], output);

    if (result != STATUS_SUCCESS) {
        return data_frame_make(cmd, STATUS_CMD_ERR, 0, NULL);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, 16, output);
}

static data_frame_tx_t *cmd_processor_viking_scan(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t card_buffer[4] = {0x00};
    status = scan_viking(card_buffer);
    if (status != STATUS_LF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    return data_frame_make(cmd, STATUS_LF_TAG_OK, sizeof(card_buffer), card_buffer);
}

static data_frame_tx_t *cmd_processor_pac_scan(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t card_id[8] = {0x00};
    status = scan_pac(card_id);
    if (status != STATUS_LF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    return data_frame_make(cmd, STATUS_LF_TAG_OK, sizeof(card_id), card_id);
}

static data_frame_tx_t *cmd_processor_viking_write_to_t55xx(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t id[4];
        uint8_t new_key[4];
        uint8_t old_keys[4]; // we can have more than one... struct just to compute offsets with min 1 key
    } PACKED payload_t;
    payload_t *payload = (payload_t *)data;
    if (length < sizeof(payload_t) || (length - offsetof(payload_t, old_keys)) % sizeof(payload->old_keys) != 0) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    status = write_viking_to_t55xx(payload->id, payload->new_key, payload->old_keys, (length - offsetof(payload_t, old_keys)) / sizeof(payload->old_keys));
    return data_frame_make(cmd, status, 0, NULL);
}


static data_frame_tx_t *cmd_processor_pac_write_to_t55xx(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t id[LF_PAC_TAG_ID_SIZE];
        uint8_t new_key[4];
        uint8_t old_keys[4];
    } PACKED payload_t;
    payload_t *payload = (payload_t *)data;
    if (length < sizeof(payload_t) || (length - offsetof(payload_t, old_keys)) % sizeof(payload->old_keys) != 0) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    status = write_pac_to_t55xx(payload->id, payload->new_key, payload->old_keys, (length - offsetof(payload_t, old_keys)) / sizeof(payload->old_keys));
    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_jablotron_scan(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t card_buffer[5] = {0x00};
    status = scan_jablotron(card_buffer);
    if (status != STATUS_LF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    return data_frame_make(cmd, STATUS_LF_TAG_OK, sizeof(card_buffer), card_buffer);
}

static data_frame_tx_t *cmd_processor_pyramid_scan(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t card_data[16] = {0};  // raw 128-bit Pyramid frame
    status = scan_pyramid(card_data);
    if (status != STATUS_LF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    return data_frame_make(cmd, STATUS_LF_TAG_OK, sizeof(card_data), card_data);
}

static data_frame_tx_t *cmd_processor_psk1_scan(uint16_t cmd, uint16_t length, uint8_t (*scan_fn)(uint8_t *)) {
    if (length != 0) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint8_t card_data[8] = {0};
    uint8_t status = scan_fn(card_data);
    return data_frame_make(cmd, status, status == STATUS_LF_TAG_OK ? sizeof(card_data) : 0,
                           status == STATUS_LF_TAG_OK ? card_data : NULL);
}

static data_frame_tx_t *cmd_processor_idteck_scan(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    return cmd_processor_psk1_scan(cmd, length, scan_idteck);
}

static data_frame_tx_t *cmd_processor_lf_auto_scan(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t result[2 + 16] = {0};  // tag type, then the protocol's scan data
    uint16_t result_len = 0;
    // A one-byte type probes support without scanning or changing a tag.
    if (length == 1 && data[0] == TAG_TYPE_PARADOX) {
        return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
    }
    if (length == 0) {
        status = scan_lf_auto(result, &result_len);
    } else if (length == 2 && data[0] == 0 && data[1] == TAG_TYPE_PARADOX) {
        status = scan_paradox(result + 2);
        result[1] = TAG_TYPE_PARADOX;
        result_len = 2 + LF_PARADOX_TAG_ID_SIZE;
    } else {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    if (status != STATUS_LF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    return data_frame_make(cmd, STATUS_LF_TAG_OK, result_len, result);
}

static data_frame_tx_t *cmd_processor_jablotron_write_to_t55xx(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t id[5];
        uint8_t new_key[4];
        uint8_t old_keys[4];
    } PACKED payload_t;
    payload_t *payload = (payload_t *)data;
    if (length < sizeof(payload_t) || (length - offsetof(payload_t, old_keys)) % sizeof(payload->old_keys) != 0) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    status = write_jablotron_to_t55xx(payload->id, payload->new_key, payload->old_keys, (length - offsetof(payload_t, old_keys)) / sizeof(payload->old_keys));
    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_lf_t55xx_write(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t block;    /* block number */
        uint8_t word[4];  /* 32-bit data word, big-endian */
        uint8_t use_pwd;  /* 1 = password write, 0 = open write */
        uint8_t pwd[4];   /* 32-bit password, big-endian (ignored when use_pwd == 0) */
        uint8_t page1;    /* 1 = target page 1, 0 = page 0 */
    } PACKED payload_t;

    if (length < sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    payload_t *p = (payload_t *)data;

    bool    page1     = (bool)p->page1;
    uint8_t max_block = page1 ? 3u : 7u;

    if (p->block > max_block) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    uint32_t word    = bytes_to_num(p->word, 4);
    uint32_t passwd  = bytes_to_num(p->pwd,  4);
    bool     use_pwd = (bool)p->use_pwd;

    status = lf_t55xx_write_block(p->block, word, passwd, use_pwd, page1);
    return data_frame_make(cmd, status, 0, NULL);
}

#define GENERIC_READ_LEN 800
#define GENERIC_READ_TIMEOUT_MS 500
static data_frame_tx_t *cmd_processor_generic_read(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t *outdata = malloc(GENERIC_READ_LEN);

    if (outdata == NULL) {
        return data_frame_make(cmd, STATUS_MEM_ERR, 0, NULL);
    }

    size_t outlen = 0;
    if (!raw_read_to_buffer(outdata, GENERIC_READ_LEN, GENERIC_READ_TIMEOUT_MS, &outlen)) {
        free(outdata);
        return data_frame_make(cmd, STATUS_CMD_ERR, 0, NULL);
    };
    data_frame_tx_t *frame = data_frame_make(cmd, STATUS_LF_TAG_OK, outlen, outdata);

    free(outdata);

    if (frame == NULL) {
        return data_frame_make(cmd, STATUS_CREATE_RESPONSE_ERR, 0, NULL);
    }

    return frame;
}

#endif


static data_frame_tx_t *cmd_processor_set_active_slot(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 || data[0] >= TAG_MAX_SLOT_NUM) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    status = storage_write_status(change_slot_auto(data[0]));
    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_set_slot_tag_type(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t num_slot;
        uint16_t tag_type;
    } PACKED payload_t;
    if (length != sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    payload_t *payload = (payload_t *)data;
    tag_specific_type_t tag_type = U16NTOHS(payload->tag_type);
    if (payload->num_slot >= TAG_MAX_SLOT_NUM || !is_tag_specific_type_valid(tag_type)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    tag_emulation_change_type(payload->num_slot, tag_type);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_delete_slot_sense_type(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t num_slot;
        uint8_t sense_type;
    } PACKED payload_t;
    payload_t *payload = (payload_t *)data;
    if ((length != sizeof(payload_t)) ||
            (payload->num_slot >= TAG_MAX_SLOT_NUM) ||
            (payload->sense_type != TAG_SENSE_HF && payload->sense_type != TAG_SENSE_LF)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    tag_emulation_delete_data(payload->num_slot, payload->sense_type);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_set_slot_data_default(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t num_slot;
        uint16_t tag_type;
    } PACKED payload_t;
    if (length != sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    payload_t *payload = (payload_t *)data;
    tag_specific_type_t tag_type = U16NTOHS(payload->tag_type);
    if (payload->num_slot >= TAG_MAX_SLOT_NUM || !is_tag_specific_type_valid(tag_type)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    // Every valid type has a factory, so a failure here is the flash write.
    status = tag_emulation_factory_data(payload->num_slot, tag_type) ? STATUS_SUCCESS : STATUS_FLASH_WRITE_FAIL;
    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_set_slot_enable(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t slot_index;
        uint8_t sense_type;
        uint8_t enabled;
    } PACKED payload_t;

    payload_t *payload = (payload_t *)data;
    if (length != sizeof(payload_t) ||
            payload->slot_index >= TAG_MAX_SLOT_NUM ||
            (payload->sense_type != TAG_SENSE_HF && payload->sense_type != TAG_SENSE_LF) ||
            payload->enabled > 1) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    uint8_t slot_now = payload->slot_index;
    bool was_enabled = is_slot_enabled(slot_now, payload->sense_type);
    tag_emulation_slot_set_enable(slot_now, payload->sense_type, payload->enabled);
    if (slot_now == tag_emulation_get_slot()) {
        // Reader mode owns the radio peripherals (including PWM0 shared with LF
        // emulation). Only update the saved flag there; tag_mode_enter() will
        // apply it after releasing the reader hardware.
        if (get_device_mode() != DEVICE_MODE_READER) {
            tag_emulation_sense_switch(payload->sense_type, payload->enabled);
        }
        if ((!payload->enabled) &&
                (!is_slot_enabled(slot_now, payload->sense_type == TAG_SENSE_HF ? TAG_SENSE_LF : TAG_SENSE_HF))) {
            // HF and LF disabled, need to change slot
            uint8_t slot_prev = tag_emulation_slot_find_next(slot_now);
            NRF_LOG_INFO("slot_now = %d, slot_prev = %d", slot_now, slot_prev);
            if (slot_prev == slot_now) {
                set_slot_light_color(RGB_MAGENTA);
            } else {
                ret_code_t result = change_slot_auto(slot_prev);
                if (result != NRF_SUCCESS) {
                    tag_emulation_slot_set_enable(slot_now, payload->sense_type, was_enabled);
                    if (get_device_mode() != DEVICE_MODE_READER) {
                        tag_emulation_sense_switch(payload->sense_type, was_enabled);
                    }
                    return data_frame_make(cmd, storage_write_status(result), 0, NULL);
                }
            }
        } else {
            light_up_by_slot();
        }
    }
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_slot_data_config_save(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    status = storage_write_status(tag_emulation_save());
    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_get_active_slot(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t slot = tag_emulation_get_slot();
    return data_frame_make(cmd, STATUS_SUCCESS, 1, &slot);
}

static data_frame_tx_t *cmd_processor_get_slot_info(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    struct {
        uint16_t hf_tag_type;
        uint16_t lf_tag_type;
    } PACKED payload[8];

    tag_slot_specific_type_t tag_types;
    for (uint8_t slot = 0; slot < 8; slot++) {
        tag_emulation_get_specific_types_by_slot(slot, &tag_types);
        payload[slot].hf_tag_type = U16HTONS(tag_types.tag_hf);
        payload[slot].lf_tag_type = U16HTONS(tag_types.tag_lf);
    }

    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(payload), (uint8_t *)&payload);
}

static data_frame_tx_t *cmd_processor_wipe_fds(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    bool success = fds_wipe();
    status = success ? STATUS_SUCCESS : STATUS_FLASH_WRITE_FAIL;
    delayed_reset(50);
    return data_frame_make(cmd, status, 0, NULL);
}

static bool get_active_em410x_type(tag_specific_type_t *tag_type_out, uint16_t *id_size_out) {
    tag_slot_specific_type_t tag_types;
    tag_emulation_get_specific_types_by_slot(tag_emulation_get_slot(), &tag_types);
    switch (tag_types.tag_lf) {
        case TAG_TYPE_EM410X:
        case TAG_TYPE_EM410X_16:
        case TAG_TYPE_EM410X_32:
        case TAG_TYPE_EM410X_64:
            *tag_type_out = tag_types.tag_lf;
            *id_size_out = LF_EM410X_TAG_ID_SIZE;
            return true;
        case TAG_TYPE_EM410X_ELECTRA:
            *tag_type_out = tag_types.tag_lf;
            *id_size_out = LF_EM410X_ELECTRA_TAG_ID_SIZE;
            return true;
        default:
            return false;
    }
}

// The active slot's LF type, if it is one that can be emulated.
static bool get_active_lf_type(tag_specific_type_t *tag_type_out, uint16_t *id_size_out) {
    tag_slot_specific_type_t tag_types;
    tag_emulation_get_specific_types_by_slot(tag_emulation_get_slot(), &tag_types);
    *tag_type_out = tag_types.tag_lf;
    *id_size_out = lf_tag_id_size(tag_types.tag_lf);
    return *id_size_out != 0;
}

static bool get_slot_lf_type(uint8_t slot, tag_specific_type_t *tag_type_out, uint16_t *id_size_out) {
    if (slot >= TAG_MAX_SLOT_NUM) return false;
    tag_slot_specific_type_t tag_types;
    tag_emulation_get_specific_types_by_slot(slot, &tag_types);
    *tag_type_out = tag_types.tag_lf;
    *id_size_out = lf_tag_id_size(tag_types.tag_lf);
    return *id_size_out != 0;
}

static uint16_t lf_record_save_length(tag_specific_type_t type, uint8_t *record, uint16_t buf_len) {
    if (lf_cycle_prepare_save(record, buf_len)) {
        if (record[LF_CYCLE_VERSION] == 6) {
            if (record[LF_CYCLE_COUNT] == 1 && !lf_cycle_has_custom_freqs(record, buf_len)) {
                return lf_tag_id_size(type);
            }
            return LF_CYCLE_SIZE;
        }
        return LF_CYCLE_SIZE_V5;
    }
    return lf_tag_id_size(type);
}

static bool lf_slot_begin_write(uint8_t slot, tag_specific_type_t *type_out, uint16_t *id_size_out,
        uint32_t *words, uint16_t words_bytes, uint8_t **buf_out, uint16_t *buf_len_out, bool *sensing_paused_out) {
    *sensing_paused_out = false;
    if (!get_slot_lf_type(slot, type_out, id_size_out)) return false;
    if (slot == tag_emulation_get_slot()) {
        tag_data_buffer_t *buffer = get_buffer_by_tag_type(*type_out);
        if (buffer == NULL) return false;
        *buf_out = buffer->buffer;
        *buf_len_out = buffer->length;
        return true;
    }
    memset(words, 0, words_bytes);
    fds_slot_record_map_t map_info;
    get_fds_map_by_slot_sense_type_for_dump(slot, TAG_SENSE_LF, &map_info);
    uint16_t record_len = words_bytes;
    if (!fds_read_sync(map_info.id, map_info.key, &record_len, (uint8_t *)words)) return false;
    *buf_out = (uint8_t *)words;
    *buf_len_out = words_bytes;
    return true;
}

static bool lf_slot_end_write(uint8_t slot, tag_specific_type_t type, uint8_t *buf, uint16_t buf_len, bool sensing_paused) {
    if (slot == tag_emulation_get_slot()) {
        tag_emulation_load_by_buffer(type, false);
        if (sensing_paused) tag_emulation_sense_run();
        return true;
    }
    uint16_t save_len = lf_record_save_length(type, buf, buf_len);
    fds_slot_record_map_t map_info;
    get_fds_map_by_slot_sense_type_for_dump(slot, TAG_SENSE_LF, &map_info);
    return fds_write_sync(map_info.id, map_info.key, save_len, buf);
}

// Replaces the card of an LF slot of `type`, clearing its card cycle. The emulation is
// stopped meanwhile: a cycle's interrupts read the cards from the buffer.
static void lf_replace_card(tag_specific_type_t type, const uint8_t *data, uint16_t size) {
    tag_data_buffer_t *buffer = get_buffer_by_tag_type(type);
    bool sensing = get_device_mode() != DEVICE_MODE_READER;
    if (sensing) tag_emulation_sense_end();
    memset(buffer->buffer, 0, buffer->length);
    memcpy(buffer->buffer, data, size);
    tag_emulation_load_by_buffer(type, false);
    if (sensing) tag_emulation_sense_run();
}

static data_frame_tx_t *cmd_processor_lf_get_slot_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 || data[0] >= TAG_MAX_SLOT_NUM) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint8_t slot = data[0];
    tag_specific_type_t tag_type;
    uint16_t id_size;
    if (!get_slot_lf_type(slot, &tag_type, &id_size)) {
        return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    }
    uint8_t resp[2 + LF_MAX_TAG_ID_SIZE] = {0};
    resp[0] = tag_type >> 8;
    resp[1] = tag_type;
    profile_list_info_t profiles;
    if (profile_list_info(slot, TAG_SENSE_LF, &profiles)) {
        uint8_t entry[PROFILE_LF_ENTRY_SIZE];
        if (!profile_lf_entry(slot, profiles.selected, entry)) return data_frame_make(cmd, STATUS_FLASH_READ_FAIL, 0, NULL);
        memcpy(resp + 2, entry + 2, id_size);
        return data_frame_make(cmd, STATUS_SUCCESS, 2 + id_size, resp);
    }
    if (slot == tag_emulation_get_slot()) {
        tag_data_buffer_t *buffer = get_buffer_by_tag_type(tag_type);
        if (buffer == NULL || buffer->length < id_size) return data_frame_make(cmd, STATUS_FLASH_READ_FAIL, 0, NULL);
        memcpy(resp + 2, buffer->buffer, id_size);
    } else {
        uint32_t record_words[(LF_CYCLE_SIZE + 3) / 4] = {0};
        fds_slot_record_map_t map_info;
        get_fds_map_by_slot_sense_type_for_dump(slot, TAG_SENSE_LF, &map_info);
        uint16_t record_len = sizeof(record_words);
        if (!fds_read_sync(map_info.id, map_info.key, &record_len, (uint8_t *)record_words) || record_len < id_size) {
            return data_frame_make(cmd, STATUS_FLASH_READ_FAIL, 0, NULL);
        }
        memcpy(resp + 2, (const uint8_t *)record_words, id_size);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, 2 + id_size, resp);
}

static data_frame_tx_t *cmd_processor_lf_set_slot_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 3 || data[0] >= TAG_MAX_SLOT_NUM) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint8_t slot = data[0];
    tag_specific_type_t tag_type = (tag_specific_type_t)(((uint16_t)data[1] << 8) | data[2]);
    uint16_t id_size = lf_tag_id_size(tag_type);
    if (id_size == 0 || length != 3 + id_size) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    tag_slot_specific_type_t tag_types;
    tag_emulation_get_specific_types_by_slot(slot, &tag_types);
    if (tag_types.tag_lf != tag_type) {
        tag_emulation_change_type(slot, tag_type);
    }
    if (slot == tag_emulation_get_slot()) {
        lf_replace_card(tag_type, data + 3, id_size);
        return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
    }
    uint32_t words[(LF_MAX_TAG_ID_SIZE + 3) / 4] = {0};
    memcpy(words, data + 3, id_size);
    fds_slot_record_map_t map_info;
    get_fds_map_by_slot_sense_type_for_dump(slot, TAG_SENSE_LF, &map_info);
    return data_frame_make(cmd, storage_write_status(fds_write_sync_result(map_info.id, map_info.key, id_size, (uint8_t *)words)), 0, NULL);
}

static data_frame_tx_t *cmd_processor_em410x_set_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != LF_EM410X_TAG_ID_SIZE && length != LF_EM410X_ELECTRA_TAG_ID_SIZE) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    uint8_t slot = tag_emulation_get_slot();
    tag_specific_type_t tag_type;
    uint16_t id_size;
    bool has_em410x = get_active_em410x_type(&tag_type, &id_size);

    if (length == LF_EM410X_ELECTRA_TAG_ID_SIZE) {
        if (!has_em410x || tag_type != TAG_TYPE_EM410X_ELECTRA) {
            tag_emulation_change_type(slot, TAG_TYPE_EM410X_ELECTRA);
        }
        tag_type = TAG_TYPE_EM410X_ELECTRA;
    } else {
        if (!has_em410x || id_size != LF_EM410X_TAG_ID_SIZE) {
            tag_emulation_change_type(slot, TAG_TYPE_EM410X);
            tag_type = TAG_TYPE_EM410X;
        }
    }

    lf_replace_card(tag_type, data, length);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

// Wire payload: extra count (0..7), then per extra card its tag type (u16, big-endian) and 16
// data bytes (its emulator data, zero-padded). How the cards are sent (next card per field
// appearance, or in turn while the field is present) is set separately (5910) and kept here.
#define LF_CYCLE_PAYLOAD_MAX (1 + (LF_CYCLE_MAX - 1) * LF_CYCLE_ENTRY_SIZE)
static data_frame_tx_t *lf_set_cycle_for_slot(uint16_t cmd, uint8_t slot, uint16_t length, uint8_t *data) {
    if (length < 1 || data[0] >= LF_CYCLE_MAX || length != 1 + data[0] * LF_CYCLE_ENTRY_SIZE) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    for (uint8_t i = 0; i < data[0]; i++) {
        const uint8_t *entry = data + 1 + i * LF_CYCLE_ENTRY_SIZE;
        if (lf_tag_id_size((tag_specific_type_t)((entry[0] << 8) | entry[1])) == 0)
            return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    tag_specific_type_t type;
    uint16_t size;
    uint32_t words[(LF_CYCLE_SIZE + 3) / 4];
    uint8_t *buf;
    uint16_t buf_len;
    bool sensing_paused;
    if (!lf_slot_begin_write(slot, &type, &size, words, sizeof(words), &buf, &buf_len, &sensing_paused)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    if (slot == tag_emulation_get_slot() && get_device_mode() != DEVICE_MODE_READER) {
        sensing_paused = true;
        tag_emulation_sense_end();
    }
    // Changing the cards keeps the mode and the slot card's frequency, so clients that only know the list don't reset them.
    lf_cycle_settings_t settings = lf_cycle_settings(buf, buf_len);
    uint32_t primary_freq = lf_cycle_freq(buf, buf_len, 0);
    memset(buf + size, 0, buf_len - size);
    // Only a real cycle (two cards or more), or a single card with a custom frequency, needs a metadata record.
    if (data[0]) {
        bool has_custom = primary_freq != LF_FREQ_DEFAULT_HZ;
        buf[LF_CYCLE_MARKER] = 0xC7;
        buf[LF_CYCLE_VERSION] = has_custom ? 6 : 5;
        buf[LF_CYCLE_COUNT] = data[0] + 1;
        lf_cycle_store_settings(buf, settings);
        memcpy(buf + LF_CYCLE_EXTRAS, data + 1, length - 1);
        if (has_custom) lf_cycle_store_freq(buf, 0, primary_freq);
    } else if (primary_freq != LF_FREQ_DEFAULT_HZ) {
        buf[LF_CYCLE_MARKER] = 0xC7;
        buf[LF_CYCLE_VERSION] = 6;
        buf[LF_CYCLE_COUNT] = 1;
        lf_cycle_store_freq(buf, 0, primary_freq);
    }
    bool ok = lf_slot_end_write(slot, type, buf, buf_len, sensing_paused);
    return data_frame_make(cmd, ok ? STATUS_SUCCESS : STATUS_FLASH_WRITE_FAIL, 0, NULL);
}

static data_frame_tx_t *cmd_processor_lf_set_cycle(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    return lf_set_cycle_for_slot(cmd, tag_emulation_get_slot(), length, data);
}

static data_frame_tx_t *cmd_processor_lf_set_slot_cycle(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 1 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    return lf_set_cycle_for_slot(cmd, data[0], length - 1, data + 1);
}

// Writes a record's cycle in the wire payload format; returns its length.
static uint16_t lf_cycle_payload(const uint8_t *record, uint16_t record_length, uint8_t *out) {
    out[0] = 0;
    if (!lf_cycle_has_list(record, record_length)) return 1;
    out[0] = record[LF_CYCLE_COUNT] - 1;
    memcpy(out + 1, record + LF_CYCLE_EXTRAS, out[0] * LF_CYCLE_ENTRY_SIZE);
    return 1 + out[0] * LF_CYCLE_ENTRY_SIZE;
}

static data_frame_tx_t *cmd_processor_lf_get_cycle(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    tag_specific_type_t type;
    uint16_t size;
    if (length || !get_active_lf_type(&type, &size)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    tag_data_buffer_t *buffer = get_buffer_by_tag_type(type);
    uint8_t response[LF_CYCLE_PAYLOAD_MAX];
    return data_frame_make(cmd, STATUS_SUCCESS, lf_cycle_payload(buffer->buffer, buffer->length, response), response);
}

// The cycle of every slot in one reply, so a client never has to switch the active slot (and run the
// LED slot animation) just to read them. Per slot, fixed 147 bytes:
//   [0..1] LF tag type (u16, big-endian; 0 = no emulated LF card, and the rest is zero)
//   [2..17] the slot's card (zero-padded)  [18..] the get-cycle payload, zero-padded
// The active slot is read from RAM (it may hold unsaved edits), the others from flash.
#define LF_ALL_CYCLES_ENTRY_SIZE (2 + LF_MAX_TAG_ID_SIZE + LF_CYCLE_PAYLOAD_MAX)
static data_frame_tx_t *cmd_processor_lf_get_all_cycles(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    static uint8_t response[TAG_MAX_SLOT_NUM * LF_ALL_CYCLES_ENTRY_SIZE];
    memset(response, 0, sizeof(response));
    uint8_t active = tag_emulation_get_slot();
    for (uint8_t slot = 0; slot < TAG_MAX_SLOT_NUM; slot++) {
        tag_slot_specific_type_t tag_types;
        tag_emulation_get_specific_types_by_slot(slot, &tag_types);
        uint16_t id_size = lf_tag_id_size(tag_types.tag_lf);
        if (id_size == 0) continue;
        uint8_t *entry = response + slot * LF_ALL_CYCLES_ENTRY_SIZE;
        profile_list_info_t profiles;
        if (profile_list_info(slot, TAG_SENSE_LF, &profiles)) {
            uint8_t card_entry[PROFILE_LF_ENTRY_SIZE];
            if (profiles.count && profile_lf_entry(slot, profiles.selected, card_entry)) {
                memcpy(entry, card_entry, 18);
                uint8_t extras = 0;
                uint8_t *dst = entry + 2 + LF_MAX_TAG_ID_SIZE;
                for (uint16_t i = 0; i < profiles.count && extras < LF_CYCLE_MAX - 1; i++) {
                    if (i == profiles.selected) continue;
                    if (!profile_lf_entry(slot, i, card_entry)) break;
                    memcpy(dst + 1 + extras * LF_CYCLE_ENTRY_SIZE, card_entry, LF_CYCLE_ENTRY_SIZE);
                    extras++;
                }
                dst[0] = extras;
            }
            continue;
        }
        // Word-aligned: FDS records are read in 4-byte words.
        uint32_t record_words[(LF_CYCLE_SIZE + 3) / 4] = {0};
        const uint8_t *record = (const uint8_t *)record_words;
        uint16_t record_length = 0;
        if (slot == active) {
            tag_data_buffer_t *buffer = get_buffer_by_tag_type(tag_types.tag_lf);
            record = buffer->buffer;
            record_length = buffer->length;
        } else {
            fds_slot_record_map_t map_info;
            get_fds_map_by_slot_sense_type_for_dump(slot, TAG_SENSE_LF, &map_info);
            record_length = sizeof(record_words);
            if (!fds_read_sync(map_info.id, map_info.key, &record_length, (uint8_t *)record_words)) record_length = 0;
        }
        entry[0] = tag_types.tag_lf >> 8;
        entry[1] = tag_types.tag_lf;
        if (record_length >= id_size) memcpy(entry + 2, record, id_size);
        lf_cycle_payload(record, record_length, entry + 2 + LF_MAX_TAG_ID_SIZE);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(response), response);
}

// Cycle mode payload: mode (0 = next card on each field appearance, 1 = cards in turn while the
// field is present), bursts per card (1..10, while present), silence between cards in 100 ms
// steps (0..30, while present). Only a slot with a card list (5907) has a mode.
static data_frame_tx_t *lf_set_cycle_mode_for_slot(uint16_t cmd, uint8_t slot, uint16_t length, uint8_t *data) {
    if (length != 3) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    lf_cycle_settings_t settings = {data[0], data[1], data[2]};
    if (!lf_cycle_settings_valid(settings)) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    tag_specific_type_t type;
    uint16_t size;
    uint32_t words[(LF_CYCLE_SIZE + 3) / 4];
    uint8_t *buf;
    uint16_t buf_len;
    bool sensing_paused;
    if (!lf_slot_begin_write(slot, &type, &size, words, sizeof(words), &buf, &buf_len, &sensing_paused) ||
            !lf_cycle_has_list(buf, buf_len)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    if (slot == tag_emulation_get_slot() && get_device_mode() != DEVICE_MODE_READER) {
        sensing_paused = true;
        tag_emulation_sense_end();
    }
    // Normalize an unsaved v4 record first, so its settings bytes are in the v5 layout.
    lf_cycle_prepare_save(buf, buf_len);
    lf_cycle_store_settings(buf, settings);
    bool ok = lf_slot_end_write(slot, type, buf, buf_len, sensing_paused);
    return data_frame_make(cmd, ok ? STATUS_SUCCESS : STATUS_FLASH_WRITE_FAIL, 0, NULL);
}

static data_frame_tx_t *cmd_processor_lf_set_cycle_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    return lf_set_cycle_mode_for_slot(cmd, tag_emulation_get_slot(), length, data);
}

static data_frame_tx_t *cmd_processor_lf_set_slot_cycle_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 1 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    return lf_set_cycle_mode_for_slot(cmd, data[0], length - 1, data + 1);
}

static void lf_cycle_mode_payload(const uint8_t *record, uint16_t record_length, uint8_t *out) {
    lf_cycle_settings_t settings = lf_cycle_settings(record, record_length);
    out[0] = settings.mode;
    out[1] = settings.bursts;
    out[2] = settings.silence;
}

static data_frame_tx_t *cmd_processor_lf_get_cycle_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    tag_specific_type_t type;
    uint16_t size;
    if (length || !get_active_lf_type(&type, &size)) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    tag_data_buffer_t *buffer = get_buffer_by_tag_type(type);
    uint8_t response[3];
    lf_cycle_mode_payload(buffer->buffer, buffer->length, response);
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(response), response);
}

// The cycle mode of every slot, 3 bytes each as in 5911 (the defaults where a slot has no LF
// card list), read like 5909: the active slot from RAM, the others from flash.
static data_frame_tx_t *cmd_processor_lf_get_all_cycle_modes(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint8_t response[TAG_MAX_SLOT_NUM * 3];
    uint8_t active = tag_emulation_get_slot();
    for (uint8_t slot = 0; slot < TAG_MAX_SLOT_NUM; slot++) {
        tag_slot_specific_type_t tag_types;
        tag_emulation_get_specific_types_by_slot(slot, &tag_types);
        uint32_t record_words[(LF_CYCLE_SIZE + 3) / 4] = {0};
        const uint8_t *record = (const uint8_t *)record_words;
        uint16_t record_length = 0;
        profile_list_info_t profiles;
        if (profile_list_info(slot, TAG_SENSE_LF, &profiles)) {
            uint8_t *dst = response + slot * 3;
            if (profiles.mode <= PROFILE_MODE_WHILE_PRESENT) {
                dst[0] = profiles.mode;
                dst[1] = profiles.timing_primary;
                dst[2] = profiles.timing_silence;
            } else {
                lf_cycle_mode_payload(record, record_length, dst);
            }
            continue;
        }
        if (lf_tag_id_size(tag_types.tag_lf) == 0) {
            // No emulated LF card: defaults.
        } else if (slot == active) {
            tag_data_buffer_t *buffer = get_buffer_by_tag_type(tag_types.tag_lf);
            record = buffer->buffer;
            record_length = buffer->length;
        } else {
            fds_slot_record_map_t map_info;
            get_fds_map_by_slot_sense_type_for_dump(slot, TAG_SENSE_LF, &map_info);
            record_length = sizeof(record_words);
            if (!fds_read_sync(map_info.id, map_info.key, &record_length, (uint8_t *)record_words)) record_length = 0;
        }
        lf_cycle_mode_payload(record, record_length, response + slot * 3);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(response), response);
}

// Per-card LF carrier frequency in Hz (0 = default 125 kHz; allowed 100000..160000).
// Payload: [count:1][freq_hz:be32 * count] where count is 1..slot_card_count.
static data_frame_tx_t *lf_set_freq_for_slot(uint16_t cmd, uint8_t slot, uint16_t length, uint8_t *data) {
    if (length < 1) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    tag_specific_type_t type;
    uint16_t size;
    uint32_t words[(LF_CYCLE_SIZE + 3) / 4];
    uint8_t *buf;
    uint16_t buf_len;
    bool sensing_paused;
    if (!lf_slot_begin_write(slot, &type, &size, words, sizeof(words), &buf, &buf_len, &sensing_paused)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint8_t current_count = lf_cycle_has_list(buf, buf_len) ? buf[LF_CYCLE_COUNT] : 1;
    uint8_t count = data[0];
    if (count < 1 || count > current_count || length != 1 + count * LF_CYCLE_FREQ_SIZE) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint32_t freqs[LF_CYCLE_MAX];
    for (uint8_t i = 0; i < current_count; i++) {
        freqs[i] = lf_cycle_freq(buf, buf_len, i);
    }
    for (uint8_t i = 0; i < count; i++) {
        uint32_t f = bytes_to_num(data + 1 + i * LF_CYCLE_FREQ_SIZE, LF_CYCLE_FREQ_SIZE);
        if (!lf_freq_valid(f)) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
        freqs[i] = lf_freq_normalize(f);
    }
    bool any_custom = false;
    for (uint8_t i = 0; i < current_count; i++) {
        if (freqs[i] != LF_FREQ_DEFAULT_HZ) {
            any_custom = true;
            break;
        }
    }
    if (slot == tag_emulation_get_slot() && get_device_mode() != DEVICE_MODE_READER) {
        sensing_paused = true;
        tag_emulation_sense_end();
    }
    if (current_count == 1) {
        memset(buf + size, 0, buf_len - size);
        if (any_custom) {
            buf[LF_CYCLE_MARKER] = 0xC7;
            buf[LF_CYCLE_VERSION] = 6;
            buf[LF_CYCLE_COUNT] = 1;
            lf_cycle_store_freq(buf, 0, freqs[0]);
        }
    } else {
        lf_cycle_prepare_save(buf, buf_len);
        buf[LF_CYCLE_VERSION] = any_custom ? 6 : 5;
        memset(buf + LF_CYCLE_FREQS, 0, LF_CYCLE_MAX * LF_CYCLE_FREQ_SIZE);
        if (any_custom) {
            for (uint8_t i = 0; i < current_count; i++) {
                lf_cycle_store_freq(buf, i, freqs[i]);
            }
        }
    }
    bool ok = lf_slot_end_write(slot, type, buf, buf_len, sensing_paused);
    return data_frame_make(cmd, ok ? STATUS_SUCCESS : STATUS_FLASH_WRITE_FAIL, 0, NULL);
}

static data_frame_tx_t *cmd_processor_lf_set_freq(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    return lf_set_freq_for_slot(cmd, tag_emulation_get_slot(), length, data);
}

static data_frame_tx_t *cmd_processor_lf_set_slot_freq(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 1 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    return lf_set_freq_for_slot(cmd, data[0], length - 1, data + 1);
}

static data_frame_tx_t *cmd_processor_lf_get_freq(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    tag_specific_type_t type;
    uint16_t size;
    if (length || !get_active_lf_type(&type, &size)) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    tag_data_buffer_t *buffer = get_buffer_by_tag_type(type);
    uint8_t count = lf_cycle_has_list(buffer->buffer, buffer->length) ? buffer->buffer[LF_CYCLE_COUNT] : 1;
    uint8_t response[LF_CYCLE_MAX * LF_CYCLE_FREQ_SIZE];
    for (uint8_t i = 0; i < count; i++) {
        num_to_bytes(lf_cycle_freq(buffer->buffer, buffer->length, i), LF_CYCLE_FREQ_SIZE, response + i * LF_CYCLE_FREQ_SIZE);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, count * LF_CYCLE_FREQ_SIZE, response);
}

// Per-slot LF frequencies without switching the active slot.
// Fixed 33 bytes per slot: [count:1][freq_hz:be32 * 8] (count=0 if slot has no emulated LF card).
#define LF_ALL_FREQS_ENTRY_SIZE (1 + LF_CYCLE_MAX * LF_CYCLE_FREQ_SIZE)
static data_frame_tx_t *cmd_processor_lf_get_all_freqs(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    static uint8_t response[TAG_MAX_SLOT_NUM * LF_ALL_FREQS_ENTRY_SIZE];
    memset(response, 0, sizeof(response));
    uint8_t active = tag_emulation_get_slot();
    for (uint8_t slot = 0; slot < TAG_MAX_SLOT_NUM; slot++) {
        tag_slot_specific_type_t tag_types;
        tag_emulation_get_specific_types_by_slot(slot, &tag_types);
        if (lf_tag_id_size(tag_types.tag_lf) == 0) continue;
        profile_list_info_t profiles;
        if (profile_list_info(slot, TAG_SENSE_LF, &profiles)) {
            uint8_t selected[PROFILE_LF_ENTRY_SIZE];
            uint8_t *entry = response + slot * LF_ALL_FREQS_ENTRY_SIZE;
            if (profiles.count && profile_lf_entry(slot, profiles.selected, selected)) {
                entry[0] = 1;
                memcpy(entry + 1, selected + 18, LF_CYCLE_FREQ_SIZE);
            }
            continue;
        }
        uint32_t record_words[(LF_CYCLE_SIZE + 3) / 4] = {0};
        const uint8_t *record = (const uint8_t *)record_words;
        uint16_t record_length = 0;
        if (slot == active) {
            tag_data_buffer_t *buffer = get_buffer_by_tag_type(tag_types.tag_lf);
            record = buffer->buffer;
            record_length = buffer->length;
        } else {
            fds_slot_record_map_t map_info;
            get_fds_map_by_slot_sense_type_for_dump(slot, TAG_SENSE_LF, &map_info);
            record_length = sizeof(record_words);
            if (!fds_read_sync(map_info.id, map_info.key, &record_length, (uint8_t *)record_words)) record_length = 0;
        }
        uint8_t *entry = response + slot * LF_ALL_FREQS_ENTRY_SIZE;
        uint8_t count = lf_cycle_has_list(record, record_length) ? record[LF_CYCLE_COUNT] : 1;
        entry[0] = count;
        for (uint8_t i = 0; i < count; i++) {
            num_to_bytes(lf_cycle_freq(record, record_length, i), LF_CYCLE_FREQ_SIZE, entry + 1 + i * LF_CYCLE_FREQ_SIZE);
        }
    }
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(response), response);
}

// Active slot LF cycle position: [index:1][count:1][emulating:1].
static data_frame_tx_t *cmd_processor_lf_get_cycle_pos(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    tag_specific_type_t type;
    uint16_t size;
    if (length || !get_active_lf_type(&type, &size)) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint8_t slot = tag_emulation_get_slot();
    profile_list_info_t profiles;
    if (profile_list_info(slot, TAG_SENSE_LF, &profiles)) {
        uint16_t p_idx = 0;
        bool emulating = false;
        lf_tag_get_profile_pos(slot, profiles.count, profiles.mode, profiles.selected, &p_idx, &emulating);
        uint8_t response[3] = {
            (uint8_t)(p_idx > 255 ? 255 : p_idx),
            (uint8_t)(profiles.count > 255 ? 255 : profiles.count),
            emulating ? 1 : 0
        };
        return data_frame_make(cmd, STATUS_SUCCESS, sizeof(response), response);
    }
    tag_data_buffer_t *buffer = get_buffer_by_tag_type(type);
    uint8_t count = lf_cycle_has_list(buffer->buffer, buffer->length) ? buffer->buffer[LF_CYCLE_COUNT] : 1;
    uint8_t index = 0;
    bool emulating = false;
    lf_tag_get_cycle_pos(slot, count, &index, &emulating);
    uint8_t response[3] = { index, count, emulating ? 1 : 0 };
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(response), response);
}

static data_frame_tx_t *cmd_processor_em410x_get_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    tag_specific_type_t tag_type;
    uint16_t id_size;
    if (!get_active_em410x_type(&tag_type, &id_size)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, data);  // no data in slot, don't send garbage
    }
    tag_data_buffer_t *buffer = get_buffer_by_tag_type(tag_type);
    uint8_t resp[2 + LF_EM410X_ELECTRA_TAG_ID_SIZE] = {0x00};
    resp[0] = tag_type >> 8;
    resp[1] = tag_type;
    memcpy(resp + 2, buffer->buffer, id_size);
    return data_frame_make(cmd, STATUS_SUCCESS, 2 + id_size, resp);
}

static data_frame_tx_t *cmd_processor_hidprox_set_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != LF_HIDPROX_TAG_ID_SIZE) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    lf_replace_card(TAG_TYPE_HID_PROX, data, LF_HIDPROX_TAG_ID_SIZE);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_hidprox_get_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    tag_slot_specific_type_t tag_types;
    tag_emulation_get_specific_types_by_slot(tag_emulation_get_slot(), &tag_types);
    if (tag_types.tag_lf != TAG_TYPE_HID_PROX) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, data);  // no data in slot, don't send garbage
    }
    tag_data_buffer_t *buffer = get_buffer_by_tag_type(TAG_TYPE_HID_PROX);
    return data_frame_make(cmd, STATUS_SUCCESS, LF_HIDPROX_TAG_ID_SIZE, buffer->buffer);
}

static data_frame_tx_t *cmd_processor_ioprox_set_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != LF_IOPROX_TAG_ID_SIZE) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    lf_replace_card(TAG_TYPE_IOPROX, data, LF_IOPROX_TAG_ID_SIZE);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_lf_set_emu_id_8(uint16_t cmd, tag_specific_type_t type, uint16_t length, uint8_t *data) {
    if (length != 8) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    lf_replace_card(type, data, 8);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_lf_get_emu_id_8(uint16_t cmd, tag_specific_type_t type, uint8_t *data) {
    tag_slot_specific_type_t tag_types;
    tag_emulation_get_specific_types_by_slot(tag_emulation_get_slot(), &tag_types);
    if (tag_types.tag_lf != type) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, data);
    }
    tag_data_buffer_t *buffer = get_buffer_by_tag_type(type);
    return data_frame_make(cmd, STATUS_SUCCESS, 8, buffer->buffer);
}

static data_frame_tx_t *cmd_processor_idteck_set_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    return cmd_processor_lf_set_emu_id_8(cmd, TAG_TYPE_IDTECK, length, data);
}

static data_frame_tx_t *cmd_processor_idteck_get_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    return cmd_processor_lf_get_emu_id_8(cmd, TAG_TYPE_IDTECK, data);
}

static data_frame_tx_t *seos_read_emu_data_for_slot(uint16_t cmd, uint8_t slot) {
    tag_specific_type_t tag_hf = TAG_TYPE_UNDEFINED;
    tag_data_buffer_t *buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, false);
    if (buffer == NULL || tag_hf != TAG_TYPE_SEOS) {
        return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    }
    nfc_tag_seos_information_t *info = (nfc_tag_seos_information_t *)buffer->buffer;
    if (info->data_len > NFC_TAG_SEOS_DATA_MAX || info->oid_len > NFC_TAG_SEOS_OID_MAX ||
            info->data_tag_len > NFC_TAG_SEOS_DATA_TAG_MAX || info->diversifier_len > NFC_TAG_SEOS_DIVERSIFIER_MAX) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    uint8_t output[1 + info->diversifier_len + 1 + info->oid_len + 1 + info->data_tag_len + 1 + info->data_len + 2];
    uint16_t offset = 0;

    output[offset++] = info->data_len;
    memcpy(output + offset, info->data, info->data_len);
    offset += info->data_len;

    output[offset++] = info->oid_len;
    memcpy(output + offset, info->oid, info->oid_len);
    offset += info->oid_len;

    output[offset++] = info->data_tag_len;
    memcpy(output + offset, info->data_tag, info->data_tag_len);
    offset += info->data_tag_len;

    output[offset++] = info->diversifier_len;
    memcpy(output + offset, info->diversifier, info->diversifier_len);
    offset += info->diversifier_len;

    output[offset++] = info->hash_alg;
    output[offset++] = info->encr_alg;

    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(output), output);
}

static data_frame_tx_t *seos_write_emu_data_for_slot(uint16_t cmd, uint8_t slot, uint16_t length, const uint8_t *data) {
    if (length < 6) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint16_t check_off = 0;
    uint8_t d_len = data[check_off++];
    if (d_len > NFC_TAG_SEOS_DATA_MAX || check_off + d_len + 5 > length) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    check_off += d_len;
    uint8_t o_len = data[check_off++];
    if (o_len > NFC_TAG_SEOS_OID_MAX || check_off + o_len + 4 > length) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    check_off += o_len;
    uint8_t t_len = data[check_off++];
    if (t_len > NFC_TAG_SEOS_DATA_TAG_MAX || check_off + t_len + 3 > length) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    check_off += t_len;
    uint8_t v_len = data[check_off++];
    if (v_len > NFC_TAG_SEOS_DIVERSIFIER_MAX || check_off + v_len + 2 > length) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);

    tag_specific_type_t tag_hf = TAG_TYPE_UNDEFINED;
    tag_data_buffer_t *buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, true);
    if (buffer == NULL || tag_hf != TAG_TYPE_SEOS) {
        return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    }
    nfc_tag_seos_information_t *info = (nfc_tag_seos_information_t *)buffer->buffer;

    uint16_t offset = 0;
    info->data_len = data[offset++];
    memcpy(info->data, data + offset, info->data_len);
    offset += info->data_len;

    info->oid_len = data[offset++];
    memcpy(info->oid, data + offset, info->oid_len);
    offset += info->oid_len;

    info->data_tag_len = data[offset++];
    memcpy(info->data_tag, data + offset, info->data_tag_len);
    offset += info->data_tag_len;

    info->diversifier_len = data[offset++];
    memcpy(info->diversifier, data + offset, info->diversifier_len);
    offset += info->diversifier_len;

    info->hash_alg = data[offset++];
    info->encr_alg = data[offset++];

    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *seos_write_emu_keys_for_slot(uint16_t cmd, uint8_t slot, uint16_t length, const uint8_t *data) {
    if (length != 16 * 3) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    tag_specific_type_t tag_hf = TAG_TYPE_UNDEFINED;
    tag_data_buffer_t *buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, true);
    if (buffer == NULL || tag_hf != TAG_TYPE_SEOS) {
        return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    }
    nfc_tag_seos_information_t *info = (nfc_tag_seos_information_t *)buffer->buffer;

    memcpy(info->authkey, data + 0, 16);
    memcpy(info->privenc, data + 16, 16);
    memcpy(info->privmac, data + 32, 16);

    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_seos_read_emu_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    return seos_read_emu_data_for_slot(cmd, tag_emulation_get_slot());
}

static data_frame_tx_t *cmd_processor_seos_read_slot_emu_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    return seos_read_emu_data_for_slot(cmd, data[0]);
}

static data_frame_tx_t *cmd_processor_seos_write_emu_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    return seos_write_emu_data_for_slot(cmd, tag_emulation_get_slot(), length, data);
}

static data_frame_tx_t *cmd_processor_seos_write_slot_emu_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 1 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    return seos_write_emu_data_for_slot(cmd, data[0], length - 1, data + 1);
}

static data_frame_tx_t *cmd_processor_seos_write_emu_keys(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    return seos_write_emu_keys_for_slot(cmd, tag_emulation_get_slot(), length, data);
}

static data_frame_tx_t *cmd_processor_seos_write_slot_emu_keys(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 1 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    return seos_write_emu_keys_for_slot(cmd, data[0], length - 1, data + 1);
}

#if defined(PROJECT_CHAMELEON_ULTRA)
// T55xx clone is only available on Chameleon Ultra; the Lite firmware
// has no LF reader hardware and does not compile the write_*_to_t55xx
// helpers in lf_reader_main.c.
static data_frame_tx_t *cmd_processor_psk1_write_to_t55xx(
    uint16_t cmd, uint16_t length, uint8_t *data,
    uint8_t (*write_fn)(uint8_t *, uint8_t *, uint8_t *, uint8_t)) {
    typedef struct {
        uint8_t card_data[8];
        uint8_t new_key[4];
        uint8_t old_keys[4];
    } PACKED payload_t;

    payload_t *payload = (payload_t *)data;

    if (length < sizeof(payload_t) ||
        (length - offsetof(payload_t, old_keys)) % sizeof(payload->old_keys) != 0) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    uint8_t old_cnt = (length - offsetof(payload_t, old_keys)) / sizeof(payload->old_keys);
    uint8_t status = write_fn(payload->card_data, payload->new_key, payload->old_keys, old_cnt);
    return data_frame_make(cmd, status, 0, NULL);
}

static data_frame_tx_t *cmd_processor_idteck_write_to_t55xx(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    return cmd_processor_psk1_write_to_t55xx(cmd, length, data, write_idteck_to_t55xx);
}

static data_frame_tx_t *cmd_processor_indala(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length == 1 && data[0] == 0) {
        return cmd_processor_psk1_scan(cmd, 0, scan_indala);
    }
    if (length > 1 && data[0] == 1) {
        return cmd_processor_psk1_write_to_t55xx(cmd, length - 1, data + 1, write_indala_to_t55xx);
    }
    return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
}
#endif

static data_frame_tx_t *cmd_processor_ioprox_get_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    tag_slot_specific_type_t tag_types;
    tag_emulation_get_specific_types_by_slot(tag_emulation_get_slot(), &tag_types);
    if (tag_types.tag_lf != TAG_TYPE_IOPROX) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, data);  // no data in slot, don't send garbage
    }
    tag_data_buffer_t *buffer = get_buffer_by_tag_type(TAG_TYPE_IOPROX);
    return data_frame_make(cmd, STATUS_SUCCESS, LF_IOPROX_TAG_ID_SIZE, buffer->buffer);
}

static data_frame_tx_t *cmd_processor_viking_set_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != LF_VIKING_TAG_ID_SIZE) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    lf_replace_card(TAG_TYPE_VIKING, data, LF_VIKING_TAG_ID_SIZE);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_viking_get_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    tag_slot_specific_type_t tag_types;
    tag_emulation_get_specific_types_by_slot(tag_emulation_get_slot(), &tag_types);
    if (tag_types.tag_lf != TAG_TYPE_VIKING) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, data);  // no data in slot, don't send garbage
    }
    tag_data_buffer_t *buffer = get_buffer_by_tag_type(TAG_TYPE_VIKING);
    return data_frame_make(cmd, STATUS_SUCCESS, LF_VIKING_TAG_ID_SIZE, buffer->buffer);
}

static data_frame_tx_t *cmd_processor_pac_set_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != LF_PAC_TAG_ID_SIZE) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    lf_replace_card(TAG_TYPE_PAC, data, LF_PAC_TAG_ID_SIZE);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_pac_get_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    tag_slot_specific_type_t tag_types;
    tag_emulation_get_specific_types_by_slot(tag_emulation_get_slot(), &tag_types);
    if (tag_types.tag_lf != TAG_TYPE_PAC) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, data);
    }
    tag_data_buffer_t *buffer = get_buffer_by_tag_type(TAG_TYPE_PAC);
    return data_frame_make(cmd, STATUS_SUCCESS, LF_PAC_TAG_ID_SIZE, buffer->buffer);
}

static data_frame_tx_t *cmd_processor_jablotron_set_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != LF_JABLOTRON_TAG_ID_SIZE) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    lf_replace_card(TAG_TYPE_JABLOTRON, data, LF_JABLOTRON_TAG_ID_SIZE);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_jablotron_get_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    tag_slot_specific_type_t tag_types;
    tag_emulation_get_specific_types_by_slot(tag_emulation_get_slot(), &tag_types);
    if (tag_types.tag_lf != TAG_TYPE_JABLOTRON) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, data);
    }
    tag_data_buffer_t *buffer = get_buffer_by_tag_type(TAG_TYPE_JABLOTRON);
    return data_frame_make(cmd, STATUS_SUCCESS, LF_JABLOTRON_TAG_ID_SIZE, buffer->buffer);
}

static data_frame_tx_t *cmd_processor_pyramid_set_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != LF_PYRAMID_TAG_ID_SIZE) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    lf_replace_card(TAG_TYPE_FARPOINTE_PYRAMID, data, LF_PYRAMID_TAG_ID_SIZE);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_pyramid_get_emu_id(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    tag_slot_specific_type_t tag_types;
    tag_emulation_get_specific_types_by_slot(tag_emulation_get_slot(), &tag_types);
    if (tag_types.tag_lf != TAG_TYPE_FARPOINTE_PYRAMID) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, data);
    }
    tag_data_buffer_t *buffer = get_buffer_by_tag_type(TAG_TYPE_FARPOINTE_PYRAMID);
    return data_frame_make(cmd, STATUS_SUCCESS, LF_PYRAMID_TAG_ID_SIZE, buffer->buffer);
}

static nfc_tag_14a_coll_res_reference_t *get_coll_res_data(bool write) {
    nfc_tag_14a_coll_res_reference_t *info;
    tag_slot_specific_type_t tag_types;

    tag_emulation_get_specific_types_by_slot(tag_emulation_get_slot(), &tag_types);

    switch (tag_types.tag_hf) {
        case TAG_TYPE_MIFARE_1024:
        case TAG_TYPE_MIFARE_2048:
        case TAG_TYPE_MIFARE_4096:
        case TAG_TYPE_MIFARE_Mini:
            info = write ? get_mifare_coll_res() : get_saved_mifare_coll_res();
            break;
        case TAG_TYPE_MF0ICU1:
        case TAG_TYPE_MF0ICU2:
        case TAG_TYPE_MF0UL11:
        case TAG_TYPE_MF0UL21:
        case TAG_TYPE_NTAG_210:
        case TAG_TYPE_NTAG_212:
        case TAG_TYPE_NTAG_213:
        case TAG_TYPE_NTAG_215:
        case TAG_TYPE_NTAG_216:
            info = nfc_tag_mf0_ntag_get_coll_res();
            break;
        case TAG_TYPE_HF14A_4:
            info = nfc_tag_14a_4_get_coll_res();
            break;
        case TAG_TYPE_SEOS:
            info = nfc_tag_seos_get_coll_res();
            break;
        default:
            // no collision resolution data for slot
            info = NULL;
            break;
    }

    return info;
}

static bool is_mf1_tag_type(tag_specific_type_t tag_hf) {
    return tag_hf == TAG_TYPE_MIFARE_Mini || tag_hf == TAG_TYPE_MIFARE_1024 ||
           tag_hf == TAG_TYPE_MIFARE_2048 || tag_hf == TAG_TYPE_MIFARE_4096;
}

static bool is_coll_res_tag_type(tag_specific_type_t tag_hf) {
    return is_mf1_tag_type(tag_hf) ||
           nfc_tag_mf0_ntag_get_nr_pages_by_tag_type(tag_hf) > 0 ||
           tag_hf == TAG_TYPE_HF14A_4 ||
           tag_hf == TAG_TYPE_SEOS;
}

static data_frame_tx_t *encode_coll_res_response(uint16_t cmd, const nfc_tag_14a_coll_res_entity_t *res) {
    if (res == NULL || !is_valid_uid_size(res->size)) {
        return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
    }
    uint8_t payload[1 + 10 + 2 + 1 + 1 + 254];
    uint16_t offset = 0;
    payload[offset++] = res->size;
    memcpy(&payload[offset], res->uid, res->size);
    offset += res->size;
    memcpy(&payload[offset], res->atqa, 2);
    offset += 2;
    payload[offset++] = res->sak[0];
    if (res->ats.length > 0 && res->ats.length <= sizeof(res->ats.data)) {
        payload[offset++] = res->ats.length;
        memcpy(&payload[offset], res->ats.data, res->ats.length);
        offset += res->ats.length;
    } else {
        payload[offset++] = 0;
    }
    return data_frame_make(cmd, STATUS_SUCCESS, offset, payload);
}

static data_frame_tx_t *cmd_processor_hf14a_get_slot_anti_coll(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    tag_specific_type_t tag_hf = TAG_TYPE_UNDEFINED;
    tag_data_buffer_t *buffer = tag_emulation_get_slot_hf_buffer(data[0], &tag_hf, false);
    if (buffer == NULL || !is_coll_res_tag_type(tag_hf)) {
        return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
    }
    return encode_coll_res_response(cmd, (const nfc_tag_14a_coll_res_entity_t *)buffer->buffer);
}

static data_frame_tx_t *hf14a_set_slot_anti_coll_impl(uint16_t cmd, uint8_t slot, uint16_t length, const uint8_t *data) {
    if ((length < 1) ||
            (!is_valid_uid_size(data[0])) ||
            (length < 1 + data[0] + 2 + 1 + 1) ||
            (length < 1 + data[0] + 2 + 1 + 1 + data[1 + data[0] + 2 + 1]) ||
            data[1 + data[0] + 2 + 1] > 254) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    tag_specific_type_t tag_hf = TAG_TYPE_UNDEFINED;
    tag_data_buffer_t *buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, true);
    if (buffer == NULL || !is_coll_res_tag_type(tag_hf)) {
        return data_frame_make(cmd, STATUS_HF_TAG_NO, 0, NULL);
    }
    nfc_tag_14a_coll_res_entity_t *res = (nfc_tag_14a_coll_res_entity_t *)buffer->buffer;
    uint16_t offset = 0;
    uint8_t uid_len = data[offset++];
    uint8_t *uid_dst = res->uid;
    uint8_t *atqa_dst = res->atqa;
    uint8_t *sak_dst = res->sak;
    if (is_mf1_tag_type(tag_hf)) {
        nfc_tag_mf1_information_t *mf1 = (nfc_tag_mf1_information_t *)buffer->buffer;
        if (mf1->config.use_mf1_coll_res && res->size == NFC_TAG_14A_UID_SINGLE_SIZE && uid_len == NFC_TAG_14A_UID_SINGLE_SIZE) {
            nfc_tag_mf1_factory_info_t *blk0 = (nfc_tag_mf1_factory_info_t *)mf1->memory[0];
            uid_dst = blk0->uid;
            atqa_dst = blk0->atqa;
            sak_dst = blk0->sak;
        }
    }
    res->size = (nfc_tag_14a_uid_size)uid_len;
    memcpy(uid_dst, &data[offset], uid_len);
    offset += uid_len;
    memcpy(atqa_dst, &data[offset], 2);
    offset += 2;
    sak_dst[0] = data[offset++];
    res->ats.length = data[offset++];
    if (res->ats.length > 0) {
        memcpy(res->ats.data, &data[offset], res->ats.length);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_hf14a_set_slot_anti_coll(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 1 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    return hf14a_set_slot_anti_coll_impl(cmd, data[0], length - 1, data + 1);
}

static data_frame_tx_t *cmd_processor_hf14a_get_anti_coll_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    nfc_tag_14a_coll_res_reference_t *info = get_coll_res_data(false);

    if (info == NULL) return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);

    // uidlen[1]|uid[uidlen]|atqa[2]|sak[1]|atslen[1]|ats[atslen]
    // dynamic length, so no struct
    uint8_t payload[1 + *info->size + 2 + 1 + 1 + 254];
    uint16_t offset = 0;
    payload[offset++] = *info->size;
    memcpy(&payload[offset], info->uid, *info->size);
    offset += *info->size;
    memcpy(&payload[offset], info->atqa, 2);
    offset += 2;
    payload[offset++] = *info->sak;
    if (info->ats->length > 0) {
        payload[offset++] = info->ats->length;
        memcpy(&payload[offset], info->ats->data, info->ats->length);
        offset += info->ats->length;
    } else {
        payload[offset++] = 0;
    }
    return data_frame_make(cmd, STATUS_SUCCESS, offset, payload);
}

static data_frame_tx_t *cmd_processor_mf1_set_detection_enable(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 || data[0] > 1) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    nfc_tag_mf1_detection_log_clear();
    nfc_tag_mf1_set_detection_enable(data[0]);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf1_get_detection_enable(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t is_enable = nfc_tag_mf1_is_detection_enable();
    return data_frame_make(cmd, STATUS_SUCCESS, 1, (uint8_t *)(&is_enable));
}

static data_frame_tx_t *cmd_processor_mf1_get_detection_count(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint32_t count = nfc_tag_mf1_detection_log_count();
    if (count == 0xFFFFFFFF) {
        count = 0;
    }
    uint32_t payload = U32HTONL(count);
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(uint32_t), (uint8_t *)&payload);
}

static data_frame_tx_t *cmd_processor_mf1_get_detection_log(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint32_t count;
    uint32_t index;
    uint8_t *resp = NULL;
    nfc_tag_mf1_auth_log_t *logs = mf1_get_auth_log(&count);
    if (length != 4 || count == 0xFFFFFFFF) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    index = U32NTOHL(*(uint32_t *)data);
    // NRF_LOG_INFO("index = %d", index);
    if (index >= count) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    resp = (uint8_t *)(logs + index);
    length = MIN(count - index, NETDATA_MAX_DATA_LENGTH / sizeof(nfc_tag_mf1_auth_log_t)) * sizeof(nfc_tag_mf1_auth_log_t);
    return data_frame_make(cmd, STATUS_SUCCESS, length, resp);
}

static data_frame_tx_t *mf1_write_emu_blocks_for_slot(uint16_t cmd, uint8_t slot, uint16_t length, const uint8_t *data) {
    if (length < 2 || (((length - 1) % NFC_TAG_MF1_DATA_SIZE) != 0)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint8_t block_index = data[0];
    uint8_t block_count = (length - 1) / NFC_TAG_MF1_DATA_SIZE;
    if (block_index + block_count > NFC_TAG_MF1_BLOCK_MAX) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    tag_specific_type_t tag_hf = TAG_TYPE_UNDEFINED;
    tag_data_buffer_t *buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, true);
    if (buffer == NULL || !is_mf1_tag_type(tag_hf)) {
        return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    }
    if (block_index + block_count > nfc_tag_mf1_get_block_max_by_tag_type(tag_hf)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    nfc_tag_mf1_information_t *info = (nfc_tag_mf1_information_t *)buffer->buffer;
    for (int i = 1, j = block_index; i < length; i += NFC_TAG_MF1_DATA_SIZE, j++) {
        memcpy(info->memory[j], &data[i], NFC_TAG_MF1_DATA_SIZE);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *mf1_read_emu_blocks_for_slot(uint16_t cmd, uint8_t slot, uint16_t length, const uint8_t *data) {
    if ((length != 2) || (data[1] < 1) || (data[1] > 32) || (data[0] + data[1] > NFC_TAG_MF1_BLOCK_MAX)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint8_t block_index = data[0];
    uint8_t block_count = data[1];
    tag_specific_type_t tag_hf = TAG_TYPE_UNDEFINED;
    tag_data_buffer_t *buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, false);
    if (buffer == NULL || !is_mf1_tag_type(tag_hf)) {
        return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    }
    if (block_index + block_count > nfc_tag_mf1_get_block_max_by_tag_type(tag_hf)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    nfc_tag_mf1_information_t *info = (nfc_tag_mf1_information_t *)buffer->buffer;
    uint16_t result_length = block_count * NFC_TAG_MF1_DATA_SIZE;
    uint8_t result_buffer[result_length];
    for (int i = 0, j = block_index; i < result_length; i += NFC_TAG_MF1_DATA_SIZE, j++) {
        memcpy(&result_buffer[i], info->memory[j], NFC_TAG_MF1_DATA_SIZE);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, result_length, result_buffer);
}

static data_frame_tx_t *cmd_processor_mf1_write_emu_block_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length == 0 || (((length - 1) % NFC_TAG_MF1_DATA_SIZE) != 0)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint8_t block_index = data[0];
    uint8_t block_count = (length - 1) / NFC_TAG_MF1_DATA_SIZE;
    if (block_index + block_count > NFC_TAG_MF1_BLOCK_MAX) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    tag_data_buffer_t *buffer = get_buffer_by_tag_type(TAG_TYPE_MIFARE_4096);
    nfc_tag_mf1_information_t *info = (nfc_tag_mf1_information_t *)buffer->buffer;
    for (int i = 1, j = block_index; i < length; i += NFC_TAG_MF1_DATA_SIZE, j++) {
        uint8_t *p_block = &data[i];
        memcpy(info->memory[j], p_block, NFC_TAG_MF1_DATA_SIZE);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf1_write_slot_emu_block_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 1 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    return mf1_write_emu_blocks_for_slot(cmd, data[0], length - 1, data + 1);
}

static data_frame_tx_t *cmd_processor_mf1_read_emu_block_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if ((length != 2) || (data[1] < 1) || (data[1] > 32) || (data[0] + data[1] > NFC_TAG_MF1_BLOCK_MAX)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint8_t block_index = data[0];
    uint8_t block_count = data[1];
    tag_data_buffer_t *buffer = get_buffer_by_tag_type(TAG_TYPE_MIFARE_4096);
    nfc_tag_mf1_information_t *info = (nfc_tag_mf1_information_t *)buffer->buffer;
    uint16_t result_length = block_count * NFC_TAG_MF1_DATA_SIZE;
    uint8_t result_buffer[result_length];
    for (int i = 0, j = block_index; i < result_length; i += NFC_TAG_MF1_DATA_SIZE, j++) {
        memcpy(&result_buffer[i], info->memory[j], NFC_TAG_MF1_DATA_SIZE);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, result_length, result_buffer);
}

static data_frame_tx_t *cmd_processor_mf1_read_slot_emu_block_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 3 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    return mf1_read_emu_blocks_for_slot(cmd, data[0], length - 1, data + 1);
}

static data_frame_tx_t *cmd_processor_mf1_get_slot_emulator_config(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    // The two-byte form queries both slot-wide families, even when another type is selected.
    if (length == 2 && data[0] < TAG_MAX_SLOT_NUM && data[1] == 1) {
        hf_slot_settings_t settings = *tag_emulation_hf_settings(data[0]);
        return data_frame_make(cmd, STATUS_SUCCESS, sizeof(settings), (uint8_t *)&settings);
    }
    if (length != 1 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint8_t slot = data[0];
    tag_specific_type_t tag_hf = TAG_TYPE_UNDEFINED;
    tag_data_buffer_t *buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, false);
    if (buffer == NULL || !is_mf1_tag_type(tag_hf)) {
        return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    }
    const nfc_tag_mf1_information_t *info = (const nfc_tag_mf1_information_t *)buffer->buffer;
    uint32_t static_nonce = (slot == tag_emulation_get_slot())
        ? nfc_tag_mf1_get_static_nonce()
        : nfc_tag_mf1_read_static_nonce_from_buffer(tag_hf, buffer->buffer);
    uint8_t resp[11] = {
        info->config.detection_enable,
        info->config.mode_gen1a_magic,
        info->config.mode_gen2_magic,
        info->config.use_mf1_coll_res,
        (uint8_t)info->config.mode_block_write,
        info->config.field_off_do_reset,
        info->config.prng_type,
        0, 0, 0, 0
    };
    num_to_bytes(static_nonce, 4, resp + 7);
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(resp), resp);
}

static data_frame_tx_t *cmd_processor_mf1_set_slot_emulator_config(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 13 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint8_t slot = data[0];
    uint8_t mask = data[1];
    if (((mask & 0x01) && data[2] > 1) ||
            ((mask & 0x02) && data[3] > 1) ||
            ((mask & 0x04) && data[4] > 1) ||
            ((mask & 0x08) && data[5] > 1) ||
            ((mask & 0x10) && data[6] > 3) ||
            ((mask & 0x20) && data[7] > 1) ||
            ((mask & 0x40) && data[8] > 2)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    hf_slot_settings_t settings = *tag_emulation_hf_settings(slot);
    if (!(settings.present & HF_SLOT_MF1)) return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    if (g_is_tag_emulating && slot == tag_emulation_get_slot()) return data_frame_make(cmd, STATUS_DEVICE_MODE_ERROR, 0, NULL);
    if ((mask & 1u) && slot == tag_emulation_get_slot() &&
            ((settings.mf1_flags >> 2) & 1u) != data[2]) nfc_tag_mf1_detection_log_clear();
    const uint8_t bits[] = {2, 1, 3, 0};
    for (unsigned i = 0; i < sizeof(bits); i++) {
        if (mask & (1u << i)) {
            uint8_t bit = bits[i];
            settings.mf1_flags = (settings.mf1_flags & ~(1u << bit)) | (data[2 + i] << bit);
        }
    }
    if (mask & 0x10) settings.mf1_mode = data[6];
    if (mask & 0x20) settings.mf1_flags = (settings.mf1_flags & ~0x10u) | (data[7] << 4);
    if (mask & 0x40) settings.mf1_flags = (settings.mf1_flags & ~0x60u) | (data[8] << 5);
    if (mask & 0x80) memcpy(settings.nonce, data + 9, 4);
    tag_emulation_set_hf_settings(slot, &settings);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *mf0_ntag_write_pages_for_slot(uint16_t cmd, uint8_t slot, uint16_t length, const uint8_t *data) {
    uint8_t byte;
    tag_specific_type_t tag_hf = TAG_TYPE_UNDEFINED;
    tag_data_buffer_t *buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, false);
    int nr_pages = buffer != NULL ? nfc_tag_mf0_ntag_get_nr_pages_by_tag_type(tag_hf) : -1;
    if (nr_pages <= 0) return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);

    if (length < 2) {
        byte = (uint8_t)nr_pages;
        return data_frame_make(cmd, STATUS_PAR_ERR, 1, &byte);
    }

    int page_index = data[0];
    int pages_count = data[1];
    int byte_length = pages_count * NFC_TAG_MF0_NTAG_DATA_SIZE;

    if (pages_count == 0) return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
    if ((page_index >= nr_pages) || (pages_count > (nr_pages - page_index)) || (((int)length - 2) < byte_length)) {
        byte = (uint8_t)nr_pages;
        return data_frame_make(cmd, STATUS_PAR_ERR, 1, &byte);
    }

    buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, true);
    nfc_tag_mf0_ntag_information_t *info = (nfc_tag_mf0_ntag_information_t *)buffer->buffer;
    memcpy(&info->memory[page_index][0], &data[2], byte_length);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *mf0_ntag_read_pages_for_slot(uint16_t cmd, uint8_t slot, uint16_t length, const uint8_t *data) {
    uint8_t byte;
    tag_specific_type_t tag_hf = TAG_TYPE_UNDEFINED;
    tag_data_buffer_t *buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, false);
    int nr_pages = buffer != NULL ? nfc_tag_mf0_ntag_get_nr_pages_by_tag_type(tag_hf) : -1;
    if (nr_pages <= 0) return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);

    if (length < 2) {
        byte = (uint8_t)nr_pages;
        return data_frame_make(cmd, STATUS_PAR_ERR, 1, &byte);
    }

    int page_index = data[0];
    int pages_count = data[1];
    if (pages_count == 0) return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);

    int total_pages = nfc_tag_mf0_ntag_get_total_pages_by_tag_type(tag_hf);
    if (page_index >= total_pages || pages_count > (total_pages - page_index) || pages_count > 64) {
        byte = (uint8_t)nr_pages;
        return data_frame_make(cmd, STATUS_PAR_ERR, 1, &byte);
    }

    nfc_tag_mf0_ntag_information_t *info = (nfc_tag_mf0_ntag_information_t *)buffer->buffer;
    return data_frame_make(cmd, STATUS_SUCCESS, pages_count * NFC_TAG_MF0_NTAG_DATA_SIZE, &info->memory[page_index][0]);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_write_emu_page_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    return mf0_ntag_write_pages_for_slot(cmd, tag_emulation_get_slot(), length, data);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_write_slot_emu_page_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 1 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    return mf0_ntag_write_pages_for_slot(cmd, data[0], length - 1, data + 1);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_get_emu_page_count(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t byte;
    uint8_t active_slot = tag_emulation_get_slot();

    tag_slot_specific_type_t active_slot_tag_types;
    tag_emulation_get_specific_types_by_slot(active_slot, &active_slot_tag_types);

    int nr_pages = nfc_tag_mf0_ntag_get_nr_pages_by_tag_type(active_slot_tag_types.tag_hf);
    // This means wrong slot type.
    if (nr_pages <= 0) return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, data);

    // Convert the int value to u8 value if it's valid.
    byte = nr_pages;
    return data_frame_make(cmd, STATUS_SUCCESS, 1, &byte);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_read_emu_page_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    return mf0_ntag_read_pages_for_slot(cmd, tag_emulation_get_slot(), length, data);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_read_slot_emu_page_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 1 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    return mf0_ntag_read_pages_for_slot(cmd, data[0], length - 1, data + 1);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_get_slot_emulator_config(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint8_t slot = data[0];
    tag_specific_type_t tag_hf = TAG_TYPE_UNDEFINED;
    tag_data_buffer_t *buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, false);
    int nr_pages = buffer != NULL ? nfc_tag_mf0_ntag_get_nr_pages_by_tag_type(tag_hf) : -1;
    if (nr_pages <= 0) {
        return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    }
    const nfc_tag_mf0_ntag_information_t *info = (const nfc_tag_mf0_ntag_information_t *)buffer->buffer;
    uint8_t resp[59] = {0};
    resp[0] = info->config.detection_enable;
    resp[1] = info->config.mode_uid_magic;
    resp[2] = (uint8_t)info->config.mode_block_write;
    resp[3] = (uint8_t)nr_pages;

    int ver_page = nfc_tag_mf0_ntag_get_version_page_by_tag_type(tag_hf);
    if (ver_page > 0) {
        resp[4] = 1;
        memcpy(resp + 5, &info->memory[ver_page][0], NFC_TAG_MF0_NTAG_VER_SIZE);
    }
    int sig_page = nfc_tag_mf0_ntag_get_signature_page_by_tag_type(tag_hf);
    if (sig_page > 0) {
        resp[13] = 1;
        memcpy(resp + 14, &info->memory[sig_page][0], NFC_TAG_MF0_NTAG_SIG_SIZE);
    }
    uint8_t ctr_mask = 0;
    for (uint8_t i = 0; i < 3; i++) {
        int ctr_page = nfc_tag_mf0_ntag_get_counter_page_by_tag_type(tag_hf, i, false);
        if (ctr_page >= 0) {
            ctr_mask |= (uint8_t)(1u << i);
            const uint8_t *ctr = &info->memory[ctr_page][0];
            bool tearing = (ctr[MF0_NTAG_AUTHLIM_OFF_IN_CTR] & MF0_NTAG_AUTHLIM_MASK_IN_CTR) != 0;
            uint8_t *dst = resp + 47 + i * 4;
            memcpy(dst, ctr, 3);
            dst[3] = tearing ? 0x00 : 0xBD;
        }
    }
    resp[46] = ctr_mask;
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(resp), resp);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_set_slot_emulator_config(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 59 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint8_t slot = data[0];
    uint8_t mask = data[1];
    if (((mask & 0x01) && data[2] > 1) ||
            ((mask & 0x02) && data[3] > 1) ||
            ((mask & 0x04) && data[4] > 3)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    hf_slot_settings_t settings = *tag_emulation_hf_settings(slot);
    if (!(settings.present & HF_SLOT_MF0)) return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    if (g_is_tag_emulating && slot == tag_emulation_get_slot()) return data_frame_make(cmd, STATUS_DEVICE_MODE_ERROR, 0, NULL);
    tag_specific_type_t tag_hf = TAG_TYPE_UNDEFINED;
    tag_data_buffer_t *buffer = NULL;
    if (mask & 0x78) {
        buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, false);
        if (!buffer || nfc_tag_mf0_ntag_get_nr_pages_by_tag_type(tag_hf) <= 0)
            return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    }
    int ver_page = (mask & 0x08) ? nfc_tag_mf0_ntag_get_version_page_by_tag_type(tag_hf) : 0;
    if ((mask & 0x08) && ver_page <= 0) return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    int sig_page = (mask & 0x10) ? nfc_tag_mf0_ntag_get_signature_page_by_tag_type(tag_hf) : 0;
    if ((mask & 0x10) && sig_page <= 0) return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    if (mask & 0x20) {
        uint8_t ctr_mask = data[45];
        for (uint8_t i = 0; i < 3; i++) {
            if ((ctr_mask & (1u << i)) && nfc_tag_mf0_ntag_get_counter_page_by_tag_type(tag_hf, i, false) < 0) {
                return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
            }
        }
    }
    if ((mask & 0x40) && nfc_tag_mf0_ntag_get_counter_page_by_tag_type(tag_hf, 0, false) < 0) {
        return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    }

    if ((mask & 1u) && slot == tag_emulation_get_slot() &&
            ((settings.mf0_flags >> 4) & 1u) != data[2]) nfc_tag_mf0_ntag_detection_log_clear();
    if (mask & 1u) settings.mf0_flags = (settings.mf0_flags & ~0x10u) | (data[2] << 4);
    if (mask & 2u) settings.mf0_flags = (settings.mf0_flags & ~1u) | data[3];
    if (mask & 4u) settings.mf0_flags = (settings.mf0_flags & ~0x0eu) | (data[4] << 1);
    if (mask & 7u) tag_emulation_set_hf_settings(slot, &settings);
    if (!buffer) return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
    buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, true);
    nfc_tag_mf0_ntag_information_t *info = (nfc_tag_mf0_ntag_information_t *)buffer->buffer;
    if (mask & 0x08) memcpy(&info->memory[ver_page][0], data + 5, NFC_TAG_MF0_NTAG_VER_SIZE);
    if (mask & 0x10) memcpy(&info->memory[sig_page][0], data + 13, NFC_TAG_MF0_NTAG_SIG_SIZE);
    if (mask & 0x20) {
        uint8_t ctr_mask = data[45];
        for (uint8_t i = 0; i < 3; i++) {
            if (!(ctr_mask & (1u << i))) continue;
            int ctr_page = nfc_tag_mf0_ntag_get_counter_page_by_tag_type(tag_hf, i, false);
            const uint8_t *src = data + 46 + i * 4;
            uint8_t *dst = &info->memory[ctr_page][0];
            if ((src[0] & 0x80) != 0) {
                dst[MF0_NTAG_AUTHLIM_OFF_IN_CTR] &= ~MF0_NTAG_TEARING_MASK_IN_AUTHLIM;
            }
            memcpy(dst, src + 1, 3);
        }
    }
    if (mask & 0x40) {
        int ctr0_page = nfc_tag_mf0_ntag_get_counter_page_by_tag_type(tag_hf, 0, false);
        info->memory[ctr0_page][MF0_NTAG_AUTHLIM_OFF_IN_CTR] &= ~MF0_NTAG_AUTHLIM_MASK_IN_CTR;
    }
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_get_version_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t *version_data = nfc_tag_mf0_ntag_get_version_data();
    if (version_data == NULL) return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);

    return data_frame_make(cmd, STATUS_SUCCESS, NFC_TAG_MF0_NTAG_VER_SIZE, version_data);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_set_version_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 8) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);

    uint8_t *version_data = nfc_tag_mf0_ntag_get_version_data();
    if (version_data == NULL) return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    memcpy(version_data, data, NFC_TAG_MF0_NTAG_VER_SIZE);

    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_get_signature_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t *signature_data = nfc_tag_mf0_ntag_get_signature_data();
    if (signature_data == NULL) return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);

    return data_frame_make(cmd, STATUS_SUCCESS, NFC_TAG_MF0_NTAG_SIG_SIZE, signature_data);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_set_signature_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != NFC_TAG_MF0_NTAG_SIG_SIZE) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);

    uint8_t *signature_data = nfc_tag_mf0_ntag_get_signature_data();
    if (signature_data == NULL) return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    memcpy(signature_data, data, NFC_TAG_MF0_NTAG_SIG_SIZE);

    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_get_counter_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);

    uint8_t index = data[0] & 0x7F;
    uint8_t *counter_data = nfc_tag_mf0_ntag_get_counter_data_by_index(index);
    if (counter_data == NULL) return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);

    bool tearing = (counter_data[MF0_NTAG_AUTHLIM_OFF_IN_CTR] & MF0_NTAG_AUTHLIM_MASK_IN_CTR) != 0;

    uint8_t response[4];
    memcpy(response, counter_data, 3);
    response[3] = tearing ? 0x00 : 0xBD;

    return data_frame_make(cmd, STATUS_SUCCESS, 4, response);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_set_counter_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 4) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);

    uint8_t index = data[0] & 0x7F;
    uint8_t *counter_data = nfc_tag_mf0_ntag_get_counter_data_by_index(index);
    if (counter_data == NULL) return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);

    // clear tearing event flag
    if ((data[0] & 0x80) == 0x80) {
        counter_data[MF0_NTAG_AUTHLIM_OFF_IN_CTR] &= ~MF0_NTAG_TEARING_MASK_IN_AUTHLIM;
    }

    // copy the actual counter value
    memcpy(counter_data, &data[1], 3);

    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_reset_auth_cnt(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    // all tags with counters support auth
    uint8_t *counter_data = nfc_tag_mf0_ntag_get_counter_data_by_index(0);
    if (counter_data == NULL) return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);

    uint8_t old_value = counter_data[MF0_NTAG_AUTHLIM_OFF_IN_CTR] & MF0_NTAG_AUTHLIM_MASK_IN_CTR;
    counter_data[MF0_NTAG_AUTHLIM_OFF_IN_CTR] &= ~MF0_NTAG_AUTHLIM_MASK_IN_CTR;

    return data_frame_make(cmd, STATUS_SUCCESS, 1, &old_value);
}

static data_frame_tx_t *cmd_processor_hf14a_set_anti_coll_data(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    // uidlen[1]|uid[uidlen]|atqa[2]|sak[1]|atslen[1]|ats[atslen]
    // dynamic length, so no struct
    if ((length < 1) || \
            (!is_valid_uid_size(data[0])) || \
            (length < 1 + data[0] + 2 + 1 + 1) || \
            (length < 1 + data[0] + 2 + 1 + 1 + data[1 + data[0] + 2 + 1])) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    nfc_tag_14a_coll_res_reference_t *info = get_coll_res_data(true);

    uint16_t offset = 0;
    *(info->size) = (nfc_tag_14a_uid_size)data[offset];
    offset++;
    memcpy(info->uid, &data[offset], *(info->size));
    offset += *(info->size);
    memcpy(info->atqa, &data[offset], 2);
    offset += 2;
    info->sak[0] = data[offset];
    offset ++;
    info->ats->length = data[offset];
    offset ++;
    memcpy(info->ats->data, &data[offset], info->ats->length);
    offset += info->ats->length;
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_set_slot_tag_nick(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 3 || length > 34) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint8_t slot = data[0];
    uint8_t sense_type = data[1];
    fds_slot_record_map_t map_info;
    if (slot >= TAG_MAX_SLOT_NUM || (sense_type != TAG_SENSE_HF && sense_type != TAG_SENSE_LF)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    get_fds_map_by_slot_sense_type_for_nick(slot, sense_type, &map_info);

    uint8_t buffer[36] ALIGN_U32 = {0};
    buffer[0] = length - 2;
    memcpy(buffer + 1, data + 2, buffer[0]);

    return data_frame_make(cmd, storage_write_status(fds_write_sync_result(map_info.id, map_info.key, sizeof(buffer), buffer)), 0, NULL);
}

static data_frame_tx_t *cmd_processor_get_slot_tag_nick(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 2) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint8_t slot = data[0];
    uint8_t sense_type = data[1];
    uint8_t buffer[36];
    fds_slot_record_map_t map_info;

    if (slot >= TAG_MAX_SLOT_NUM || (sense_type != TAG_SENSE_HF && sense_type != TAG_SENSE_LF)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    get_fds_map_by_slot_sense_type_for_nick(slot, sense_type, &map_info);
    uint16_t buffer_length = sizeof(buffer);
    bool ret = fds_read_sync(map_info.id, map_info.key, &buffer_length, buffer);
    if (!ret) {
        return data_frame_make(cmd, STATUS_FLASH_READ_FAIL, 0, NULL);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, buffer[0], &buffer[1]);
}

static data_frame_tx_t *cmd_processor_get_all_slot_nicks(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t response_buffer[TAG_MAX_SLOT_NUM * 2 * 37]; // Max possible size: 8 slots * 2 sense types * (1 byte length + 36 bytes nick)
    uint16_t response_length = 0;

    for (uint8_t slot = 0; slot < TAG_MAX_SLOT_NUM; slot++) {
        uint8_t hf_buffer[36];
        fds_slot_record_map_t hf_map_info;
        get_fds_map_by_slot_sense_type_for_nick(slot, TAG_SENSE_HF, &hf_map_info);
        uint16_t hf_buffer_length = sizeof(hf_buffer);
        bool hf_ret = fds_read_sync(hf_map_info.id, hf_map_info.key, &hf_buffer_length, hf_buffer);

        if (hf_ret && hf_buffer_length > 0) {
            response_buffer[response_length++] = hf_buffer[0];
            for (uint8_t i = 1; i <= hf_buffer[0] && i < hf_buffer_length; i++) {
                response_buffer[response_length++] = hf_buffer[i];
            }
        } else {
            response_buffer[response_length++] = 0;
        }

        uint8_t lf_buffer[36];
        fds_slot_record_map_t lf_map_info;
        get_fds_map_by_slot_sense_type_for_nick(slot, TAG_SENSE_LF, &lf_map_info);
        uint16_t lf_buffer_length = sizeof(lf_buffer);
        bool lf_ret = fds_read_sync(lf_map_info.id, lf_map_info.key, &lf_buffer_length, lf_buffer);

        if (lf_ret && lf_buffer_length > 0) {
            response_buffer[response_length++] = lf_buffer[0];
            for (uint8_t i = 1; i <= lf_buffer[0] && i < lf_buffer_length; i++) {
                response_buffer[response_length++] = lf_buffer[i];
            }
        } else {
            response_buffer[response_length++] = 0;
        }
    }

    return data_frame_make(cmd, STATUS_SUCCESS, response_length, response_buffer);
}

static data_frame_tx_t *cmd_processor_delete_slot_tag_nick(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 2) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint8_t slot = data[0];
    uint8_t sense_type = data[1];
    fds_slot_record_map_t map_info;

    if (slot >= TAG_MAX_SLOT_NUM || (sense_type != TAG_SENSE_HF && sense_type != TAG_SENSE_LF)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    get_fds_map_by_slot_sense_type_for_nick(slot, sense_type, &map_info);
    bool ret = fds_delete_sync(map_info.id, map_info.key);
    if (!ret) {
        return data_frame_make(cmd, STATUS_FLASH_WRITE_FAIL, 0, NULL);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_set_slot_color(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t slot;
        uint8_t sense_type;
        uint8_t rgb[3];     // 0,0,0 resets to the legacy HF/LF color
    } PACKED payload_t;
    payload_t *payload = (payload_t *)data;
    if (length != sizeof(payload_t) ||
            payload->slot >= TAG_MAX_SLOT_NUM ||
            (payload->sense_type != TAG_SENSE_HF && payload->sense_type != TAG_SENSE_LF)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint32_t color = (payload->rgb[0] << 16) | (payload->rgb[1] << 8) | payload->rgb[2];
    tag_emulation_slot_set_color(payload->slot, payload->sense_type, color);
    if (payload->slot == tag_emulation_get_slot() && rgb_slot_indicator_is_shown()) {
        light_up_by_slot();
    }
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_get_all_slot_colors(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t colors[TAG_MAX_SLOT_NUM][2][3];     // per slot: HF RGB, LF RGB; 0,0,0 = not set
    for (uint8_t slot = 0; slot < TAG_MAX_SLOT_NUM; slot++) {
        for (uint8_t i = 0; i < 2; i++) {
            uint32_t color = tag_emulation_slot_get_color(slot, i == 0 ? TAG_SENSE_HF : TAG_SENSE_LF);
            colors[slot][i][0] = color >> 16;
            colors[slot][i][1] = color >> 8;
            colors[slot][i][2] = color;
        }
    }
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(colors), (uint8_t *)colors);
}

static data_frame_tx_t *cmd_processor_set_slot_color_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t slot;
        uint8_t sense_type;
        uint8_t mode;       // 0 = Default, 1 = Card (active profile color), 2 = Custom
        uint8_t rgb[3];     // Fallback RGB in Card mode, fixed RGB in Custom mode
    } PACKED payload_t;
    payload_t *payload = (payload_t *)data;
    if (length != sizeof(payload_t) ||
            payload->slot >= TAG_MAX_SLOT_NUM ||
            (payload->sense_type != TAG_SENSE_HF && payload->sense_type != TAG_SENSE_LF) ||
            payload->mode > SLOT_COLOR_MODE_CUSTOM) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint32_t color = ((uint32_t)payload->rgb[0] << 16) | ((uint32_t)payload->rgb[1] << 8) | payload->rgb[2];
    tag_emulation_slot_set_color_mode(payload->slot, payload->sense_type, (tag_slot_color_mode_t)payload->mode, color);
    if (payload->slot == tag_emulation_get_slot() && rgb_slot_indicator_is_shown()) {
        light_up_by_slot();
    }
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_get_all_slot_color_modes(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t modes[TAG_MAX_SLOT_NUM][2];         // per slot: HF mode, LF mode (0=Default, 1=Card, 2=Custom)
    for (uint8_t slot = 0; slot < TAG_MAX_SLOT_NUM; slot++) {
        modes[slot][0] = (uint8_t)tag_emulation_slot_get_color_mode(slot, TAG_SENSE_HF);
        modes[slot][1] = (uint8_t)tag_emulation_slot_get_color_mode(slot, TAG_SENSE_LF);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(modes), (uint8_t *)modes);
}

static data_frame_tx_t *cmd_processor_mf1_get_emulator_config(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t mf1_info[5] = {};
    mf1_info[0] = nfc_tag_mf1_is_detection_enable();
    mf1_info[1] = nfc_tag_mf1_is_gen1a_magic_mode();
    mf1_info[2] = nfc_tag_mf1_is_gen2_magic_mode();
    mf1_info[3] = nfc_tag_mf1_is_use_mf1_coll_res();
    mf1_info[4] = nfc_tag_mf1_get_write_mode();
    return data_frame_make(cmd, STATUS_SUCCESS, 5, mf1_info);
}

static data_frame_tx_t *cmd_processor_mf1_get_prng_type(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    // The first byte remains compatible with clients expecting only the PRNG type.
    uint8_t config[5] = { nfc_tag_mf1_get_prng_type() };
    num_to_bytes(nfc_tag_mf1_get_static_nonce(), 4, config + 1);
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(config), config);
}

static data_frame_tx_t *cmd_processor_mf1_set_prng_type(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if ((length != 1 && length != 5) || data[0] > 2) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    nfc_tag_mf1_set_prng_type(data[0]);
    if (length == 5) {
        nfc_tag_mf1_set_static_nonce(bytes_to_num(data + 1, 4));
    }
    return data_frame_make(cmd, STATUS_SUCCESS, length, data);
}

static data_frame_tx_t *cmd_processor_mf1_get_gen1a_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t mode = nfc_tag_mf1_is_gen1a_magic_mode();
    return data_frame_make(cmd, STATUS_SUCCESS, 1, &mode);
}

static data_frame_tx_t *cmd_processor_mf1_set_gen1a_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 && data[0] > 1) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    nfc_tag_mf1_set_gen1a_magic_mode(data[0]);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf1_get_gen2_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t mode = nfc_tag_mf1_is_gen2_magic_mode();
    return data_frame_make(cmd, STATUS_SUCCESS, 1, &mode);
}

static data_frame_tx_t *cmd_processor_mf1_set_gen2_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 && data[0] > 1) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    nfc_tag_mf1_set_gen2_magic_mode(data[0]);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf1_get_block_anti_coll_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t mode = nfc_tag_mf1_is_use_mf1_coll_res();
    return data_frame_make(cmd, STATUS_SUCCESS, 1, &mode);
}

static data_frame_tx_t *cmd_processor_mf1_set_block_anti_coll_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 && data[0] > 1) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    nfc_tag_mf1_set_use_mf1_coll_res(data[0]);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf1_get_write_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t mode = nfc_tag_mf1_get_write_mode();
    return data_frame_make(cmd, STATUS_SUCCESS, 1, &mode);
}

static data_frame_tx_t *cmd_processor_mf1_set_write_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 || data[0] > 3) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    nfc_tag_mf1_set_write_mode(data[0]);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf1_get_field_off_do_reset(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t enable = nfc_tag_mf1_is_field_off_do_reset();
    return data_frame_make(cmd, STATUS_SUCCESS, 1, &enable);
}

static data_frame_tx_t *cmd_processor_mf1_set_field_off_do_reset(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 || data[0] >= 2) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    nfc_tag_mf1_set_field_off_do_reset(data[0]);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_get_enabled_slots(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    struct {
        uint8_t enabled_hf;
        uint8_t enabled_lf;
    } PACKED payload[8];
    for (uint8_t slot = 0; slot < 8; slot++) {
        payload[slot].enabled_hf = is_slot_enabled(slot, TAG_SENSE_HF);
        payload[slot].enabled_lf = is_slot_enabled(slot, TAG_SENSE_LF);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(payload), (uint8_t *)&payload);
}

static data_frame_tx_t *cmd_processor_get_ble_connect_key(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    return data_frame_make(cmd, STATUS_SUCCESS, BLE_PAIRING_KEY_LEN, settings_get_ble_connect_key());
}

static data_frame_tx_t *cmd_processor_set_ble_connect_key(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != BLE_PAIRING_KEY_LEN) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    // Must be 6 ASCII characters, can only be 0-9.
    bool is_valid_key = true;
    for (uint8_t i = 0; i < BLE_PAIRING_KEY_LEN; i++) {
        if (data[i] < '0' || data[i] > '9') {
            is_valid_key = false;
            break;
        }
    }
    if (!is_valid_key) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    // Key is valid, we can update to config
    settings_set_ble_connect_key(data);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_delete_all_ble_bonds(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    advertising_stop();
    delete_bonds_all();
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

#if defined(PROJECT_CHAMELEON_ULTRA)


/**
 * before reader run, reset reader and on antenna,
 * we must to wait some time, to init picc(power).
 */
static data_frame_tx_t *before_reader_run(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    device_mode_t mode = get_device_mode();
    if (mode != DEVICE_MODE_READER) {
        return data_frame_make(cmd, STATUS_DEVICE_MODE_ERROR, 0, NULL);
    }
    return NULL;
}


/**
 * before reader run, reset reader and on antenna,
 * we must to wait some time, to init picc(power).
 */
static data_frame_tx_t *before_hf_reader_run(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    data_frame_tx_t *ret = before_reader_run(cmd, status, length, data);
    if (ret == NULL) {
        hf14a_4_session_reset(false);
        pcd_14a_reader_reset();
        pcd_14a_reader_antenna_on();
        bsp_delay_ms(8);
    }
    return ret;
}

/**
 * after reader run, off antenna, to keep battery.
 */
static data_frame_tx_t *after_hf_reader_run(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    pcd_14a_reader_antenna_off();
    return NULL;
}

#endif

// fct will be defined after m_data_cmd_map because we need to know its size
data_frame_tx_t *cmd_processor_get_device_capabilities(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data);

static data_frame_tx_t *cmd_processor_mf0_ntag_get_uid_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    int rc = nfc_tag_mf0_ntag_get_uid_mode();
    if (rc < 0) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    else {
        uint8_t mode = rc;
        return data_frame_make(cmd, STATUS_SUCCESS, 1, &mode);
    }
}

static data_frame_tx_t *cmd_processor_mf0_ntag_set_uid_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 || !nfc_tag_mf0_ntag_set_uid_mode(data[0] != 0)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_get_write_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t mode = nfc_tag_mf0_ntag_get_write_mode();
    return data_frame_make(cmd, STATUS_SUCCESS, 1, &mode);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_set_write_mode(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 || data[0] > 4) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    nfc_tag_mf0_ntag_set_write_mode(data[0]);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_set_detection_enable(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 1 || data[0] > 1) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    nfc_tag_mf0_ntag_detection_log_clear();
    nfc_tag_mf0_ntag_set_detection_enable(data[0]);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_get_detection_enable(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t is_enable = nfc_tag_mf0_ntag_is_detection_enable();
    return data_frame_make(cmd, STATUS_SUCCESS, 1, (uint8_t *)(&is_enable));
}

static data_frame_tx_t *cmd_processor_mf0_ntag_get_detection_count(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint32_t count = nfc_tag_mf0_ntag_detection_log_count();
    if (count == 0xFFFFFFFF) {
        count = 0;
    }
    uint32_t payload = U32HTONL(count);
    return data_frame_make(cmd, STATUS_SUCCESS, sizeof(uint32_t), (uint8_t *)&payload);
}

static data_frame_tx_t *cmd_processor_mf0_ntag_get_detection_log(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint32_t count;
    uint32_t index;
    uint8_t *resp = NULL;
    nfc_tag_mf0_ntag_auth_log_t *logs = mf0_get_auth_log(&count);
    if (length != 4 || count == 0xFFFFFFFF) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    index = U32NTOHL(*(uint32_t *)data);
    if (index >= count) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    resp = (uint8_t *)(logs + index);
    length = MIN(count - index, NETDATA_MAX_DATA_LENGTH / sizeof(nfc_tag_mf0_ntag_auth_log_t)) * sizeof(nfc_tag_mf0_ntag_auth_log_t);
    return data_frame_make(cmd, STATUS_SUCCESS, length, resp);
}

static data_frame_tx_t *cmd_processor_mf0_get_emulator_config(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t mf0_info[3] = {};
    mf0_info[0] = nfc_tag_mf0_ntag_is_detection_enable();
    mf0_info[1] = nfc_tag_mf0_ntag_get_uid_mode();
    mf0_info[2] = nfc_tag_mf0_ntag_get_write_mode();
    return data_frame_make(cmd, STATUS_SUCCESS, 3, mf0_info);
}

/**
 * (cmd -> processor) function map, the map struct is:
 *       cmd code                               before process               cmd processor                                after process
 */
#if defined(PROJECT_CHAMELEON_ULTRA)
/* Optional trailing password: presence, including zero, means LOGIN. */
static bool em4x05_take_password(const uint8_t *data, uint16_t length, uint16_t offset, uint32_t *pwd) {
    *pwd = 0;
    if (length >= offset + 4) {
        *pwd = bytes_to_num((uint8_t *)data + offset, 4);
    }
    return length >= offset + 4;
}

static data_frame_tx_t *cmd_processor_em4x05_scan(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    // Optional [2][pwd:4] runs the same read-only check with edge diagnostics.
    if (length == 5 && data[0] == 2) {
        uint8_t trace[EM4X05_TRACE_SIZE];
        start_lf_125khz_radio();
        bsp_delay_ms(10);
        em4x05_login_trace(bytes_to_num(data + 1, 4), trace);
        stop_lf_125khz_radio();
        return data_frame_make(cmd, STATUS_LF_TAG_OK, sizeof(trace), trace);
    }
    // Extension v1: [1] queries support; [1][pwd:4] checks LOGIN without writes.
    // Distinct one-byte responses let clients reject older firmware before mutation.
    if ((length == 1 || length == 5) && data[0] == 1) {
        uint8_t result = 1;
        if (length == 5) {
            start_lf_125khz_radio();
            bsp_delay_ms(10);
            result = em4x05_login(bytes_to_num(data + 1, 4)) ? 1 : 0;
            stop_lf_125khz_radio();
        }
        return data_frame_make(cmd, STATUS_LF_TAG_OK, 1, &result);
    }
    if (length != 0 && length != 4) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    em4x05_data_t tag = {0};
    tag.use_password = em4x05_take_password(data, length, 0, &tag.password);
    status = scan_em4x05(&tag);
    if (status != STATUS_LF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    struct {
        uint32_t config;
        uint32_t uid;
        uint32_t uid_hi;
        uint8_t  is_em4x69;
        uint8_t  uid_block;
    } PACKED payload;
    payload.config    = U32HTONL(tag.config);
    payload.uid       = U32HTONL(tag.uid);
    payload.uid_hi    = U32HTONL(tag.uid_hi);
    payload.is_em4x69 = tag.is_em4x69 ? 1 : 0;
    payload.uid_block = tag.uid_block;
    return data_frame_make(cmd, STATUS_LF_TAG_OK, sizeof(payload), (uint8_t *)&payload);
}

/* Request: [id:5][pwd:4, optional]. Verified by reading the EM410x ID back. */
static data_frame_tx_t *cmd_processor_em410x_write_to_em4x05(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    // Extended request: [id-length:1][id:5/13][flags:1][old-pwd:4][new-pwd:4].
    // flags: bits 0..1 = keep/clear/set; bit 4 = old password present.
    if ((length == 15 && data[0] == 5) || (length == 23 && data[0] == 13)) {
        uint8_t n = data[0], flags = data[1 + n];
        if ((flags & ~0x13) || (flags & 3) > 2 || ((flags & 3) == 2 && !(flags & 0x10)))
            return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
        status = em4x05_clone(data + 1, n, bytes_to_num(data + 2 + n, 4), (flags & 0x10) != 0,
                              flags & 3, bytes_to_num(data + 6 + n, 4));
        return data_frame_make(cmd, status, 0, NULL);
    }
    if (length != 5 && length != 9) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint32_t pwd;
    bool use_pwd = em4x05_take_password(data, length, 5, &pwd);
    status = write_em410x_to_em4x05(data, pwd, use_pwd);
    return data_frame_make(cmd, status, 0, NULL);
}

/* Request: [block:1][word:4 big-endian][pwd:4, optional]. Not verified. */
static data_frame_tx_t *cmd_processor_em4x05_write_word(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if ((length != 5 && length != 9) || data[0] >= EM4X05_BLOCK_COUNT) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint32_t pwd;
    bool use_pwd = em4x05_take_password(data, length, 5, &pwd);
    status = em4x05_write_word(data[0], bytes_to_num(data + 1, 4), pwd, use_pwd);
    return data_frame_make(cmd, status, 0, NULL);
}

/* Request: [block:1][pwd:4, optional]. Response: [word:4 big-endian]. */
static data_frame_tx_t *cmd_processor_em4x05_read_word(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if ((length != 1 && length != 5) || data[0] >= EM4X05_BLOCK_COUNT) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint32_t pwd;
    bool use_pwd = em4x05_take_password(data, length, 1, &pwd);
    start_lf_125khz_radio();
    bsp_delay_ms(10);
    if (use_pwd) {
        if (!em4x05_login(pwd)) {
            stop_lf_125khz_radio();
            return data_frame_make(cmd, STATUS_LF_TAG_LOGIN_REQUIRED, 0, NULL);
        }
    }
    uint32_t word = 0;
    bool ok = em4x05_read_word(data[0], &word, 80);
    stop_lf_125khz_radio();
    if (!ok) {
        return data_frame_make(cmd, STATUS_LF_TAG_NO_FOUND, 0, NULL);
    }
    uint32_t be = U32HTONL(word);
    return data_frame_make(cmd, STATUS_LF_TAG_OK, sizeof(be), (uint8_t *)&be);
}

static size_t m_lf_sniff_len = 0;
static uint32_t m_lf_sniff_id;

static data_frame_tx_t *cmd_processor_lf_sniff(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    /* Optional 2-byte big-endian timeout in ms (default 2000ms), and optional
     * 2-byte big-endian max sample count (4-byte request = chunked mode, returns [capture_id:be32,total_len:be32]). */
    uint32_t timeout_ms = 2000;
    if (length >= 2) {
        timeout_ms = ((uint32_t)data[0] << 8) | data[1];
        if (timeout_ms == 0 || timeout_ms > 10000) timeout_ms = 2000;
    }

    bool chunked = (length >= 4);
    size_t max_samples = LF_SNIFF_LEGACY_MAX_SAMPLES;
    if (chunked) {
        max_samples = ((size_t)data[2] << 8) | data[3];
        if (max_samples == 0 || max_samples > LF_SNIFF_MAX_SAMPLES) {
            max_samples = LF_SNIFF_MAX_SAMPLES;
        }
    }

    lf_capture_invalidate();
    m_lf_sniff_id = g_lf_capture_id;
    m_lf_sniff_len = 0;
    size_t outlen = 0;
    if (!raw_read_to_buffer(g_lf_capture_buf, max_samples, timeout_ms, &outlen)) {
        return data_frame_make(cmd, STATUS_CMD_ERR, 0, NULL);
    }
    m_lf_sniff_len = outlen;

    if (outlen == 0) {
        return data_frame_make(cmd, STATUS_LF_TAG_NO_FOUND, 0, NULL);
    }
    if (chunked) {
        uint8_t total_be[8] = {
            (uint8_t)(m_lf_sniff_id >> 24),
            (uint8_t)(m_lf_sniff_id >> 16),
            (uint8_t)(m_lf_sniff_id >> 8),
            (uint8_t)m_lf_sniff_id,
            (uint8_t)(outlen >> 24),
            (uint8_t)(outlen >> 16),
            (uint8_t)(outlen >> 8),
            (uint8_t)outlen,
        };
        return data_frame_make(cmd, STATUS_LF_TAG_OK, sizeof(total_be), total_be);
    }
    return data_frame_make(cmd, STATUS_LF_TAG_OK, (uint16_t)outlen, g_lf_capture_buf);
}

static data_frame_tx_t *cmd_processor_lf_sniff_chunk(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length != 10) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint32_t id = ((uint32_t)data[0] << 24) | ((uint32_t)data[1] << 16) |
                  ((uint32_t)data[2] << 8) | data[3];
    uint32_t offset = ((uint32_t)data[4] << 24) | ((uint32_t)data[5] << 16) |
                      ((uint32_t)data[6] << 8) | data[7];
    uint16_t req_len = ((uint16_t)data[8] << 8) | data[9];
    if (id != m_lf_sniff_id || id != g_lf_capture_id ||
            offset >= m_lf_sniff_len || req_len == 0) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    size_t avail = m_lf_sniff_len - offset;
    size_t chunk_len = MIN(avail, (size_t)req_len);
    chunk_len = MIN(chunk_len, (size_t)LF_SNIFF_LEGACY_MAX_SAMPLES);
    return data_frame_make(cmd, STATUS_SUCCESS, (uint16_t)chunk_len, g_lf_capture_buf + offset);
}

#define PCF7931_READ_RAW        0x01    /* debug: [0x01][offset u16 BE][source] -> raw envelope chunk */

#define PCF7931_WRITE_PWD       0x01    /* send the password                     */
#define PCF7931_WRITE_FORCE     0x02    /* allow block 0                         */
#define PCF7931_WRITE_DEBUG     0x04    /* keep an envelope capture of the write */

static data_frame_tx_t *cmd_processor_pcf7931_read(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length > 0) {
        if (length != 4 || data[0] != PCF7931_READ_RAW) {
            return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
        }
        uint8_t chunk[1024];
        uint16_t offset = ((uint16_t)data[1] << 8) | data[2];
        uint16_t n = pcf7931_capture_raw(chunk, sizeof(chunk), offset, data[3]);
        return data_frame_make(cmd, STATUS_LF_TAG_OK, n, chunk);
    }
    pcf7931_data_t tag;
    status = scan_pcf7931(&tag);
    if (status != STATUS_LF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    struct {
        uint8_t block_valid;
        uint8_t mem[PCF7931_MEM_SIZE];
        uint8_t period;
        uint8_t flags;
        uint8_t copies[PCF7931_BLOCK_COUNT];
    } PACKED payload;
    payload.block_valid = tag.block_valid;
    memcpy(payload.mem, tag.mem, PCF7931_MEM_SIZE);
    payload.period = tag.period;
    payload.flags  = tag.flags;
    memcpy(payload.copies, tag.copies, PCF7931_BLOCK_COUNT);
    return data_frame_make(cmd, STATUS_LF_TAG_OK, sizeof(payload), (uint8_t *)&payload);
}

static data_frame_tx_t *cmd_processor_pcf7931_write(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    typedef struct {
        uint8_t block;                     /* target block 0-7                 */
        uint8_t byte_addr;                 /* target byte 0-15                 */
        uint8_t data;                      /* byte value to write              */
        uint8_t flags;                     /* PCF7931_WRITE_*                  */
        uint8_t pwd[PCF7931_PASSWORD_LEN]; /* 56-bit password                  */
    } PACKED payload_t;

    if (length < sizeof(payload_t)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    payload_t *p = (payload_t *)data;

    if (p->block >= PCF7931_BLOCK_COUNT || p->byte_addr >= PCF7931_BLOCK_SIZE) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    /* Block 0 holds the password, PAC and the irreversible BWP bits. */
    if (p->block == 0 && !(p->flags & PCF7931_WRITE_FORCE)) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    pcf7931_write_result_t res;
    status = pcf7931_write_byte(p->block, p->byte_addr, p->data, p->pwd,
                                (p->flags & PCF7931_WRITE_PWD) != 0,
                                (p->flags & PCF7931_WRITE_DEBUG) != 0, &res);
    if (status != STATUS_LF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    struct {
        uint8_t  verified;
        uint8_t  rb_valid;
        uint8_t  rb_block[PCF7931_BLOCK_SIZE];
        uint16_t first_rise_a;
        uint16_t first_rise_b;
        uint16_t rb_offset;
        uint16_t pulse_at;
        uint16_t tx_end;
        uint16_t raw_start;
    } PACKED reply;
    reply.verified     = res.verified ? 1 : 0;
    reply.rb_valid     = res.rb_valid ? 1 : 0;
    memcpy(reply.rb_block, res.rb_block, PCF7931_BLOCK_SIZE);
    reply.first_rise_a = U16HTONS(res.first_rise_a);
    reply.first_rise_b = U16HTONS(res.first_rise_b);
    reply.rb_offset    = U16HTONS(res.rb_offset);
    reply.pulse_at     = U16HTONS(res.pulse_at);
    reply.tx_end       = U16HTONS(res.tx_end);
    reply.raw_start    = U16HTONS(res.raw_start);
    return data_frame_make(cmd, STATUS_LF_TAG_OK, sizeof(reply), (uint8_t *)&reply);
}

/* ========================================================================
 * HF14A AUTH TRACE - full anticoll + Crypto1 auth flow, every frame returned.
 *
 * Performs a complete reader-side auth sequence against a real MIFARE Classic
 * tag and packs every wire frame (synthesized anticoll + actual auth) into the
 * same trace-buffer format used by `hf 14a sniff`, so the existing host-side
 * decoder can render the full exchange.
 *
 * Buffer format (identical to hf 14a sniff): [bits_be16][data...] per frame.
 * Bit15 of the bit-count header: 0 = reader→card, 1 = card→reader.
 *
 * Request payload: [type:1][block:1][key:6]   - 8 bytes total
 *   type:  PICC_AUTHENT1A (0x60) or PICC_AUTHENT1B (0x61)
 *   block: target block number
 *   key:   6-byte sector key
 *
 * Response payload: packed frame buffer, decoded host-side.
 * Status: STATUS_HF_TAG_OK if the auth completed (NT, NR||AR, AT all captured),
 *         STATUS_HF_TAG_NO if no card was found,
 *         STATUS_MF_ERR_AUTH if AT was wrong or missing (partial trace returned),
 *         STATUS_PAR_ERR on bad payload length.
 * ======================================================================== */
#define HF_AUTH_TRACE_BUF_SIZE 256

static uint8_t  m_auth_trace_buf[HF_AUTH_TRACE_BUF_SIZE];
static uint16_t m_auth_trace_len = 0;

/* Append one frame to the trace buffer, mirroring hf14a_sniff_store(). */
static void auth_trace_store(const uint8_t *data, uint16_t szBits, bool is_tx) {
    uint16_t szBytes = (szBits + 7) / 8;
    if (m_auth_trace_len + 2 + szBytes > HF_AUTH_TRACE_BUF_SIZE) return;
    uint16_t hdr = szBits | (is_tx ? 0x8000u : 0x0000u);
    m_auth_trace_buf[m_auth_trace_len++] = (hdr >> 8) & 0xFF;
    m_auth_trace_buf[m_auth_trace_len++] =  hdr        & 0xFF;
    memcpy(&m_auth_trace_buf[m_auth_trace_len], data, szBytes);
    m_auth_trace_len += szBytes;
}

/* Synthesize the anticoll/SELECT/SAK/RATS/ATS frames from a populated tag
 * struct. The wire frames during scan_auto are perfectly determined by the
 * tag descriptor, so we reconstruct them rather than tap rc522.c.
 *
 * For 4-byte UID (cascade=1): CL1 with full UID.
 * For 7-byte UID (cascade=2): CL1 with CT||UID0..2, CL2 with UID3..6.
 * For 10-byte UID (cascade=3): CL1, CL2, CL3.
 *
 * The "first SAK" for an incomplete UID has bit 2 set (cascade flag); we
 * synthesize it as 0x04 (cascade required, no further info), which matches
 * what every real cascading tag returns. Final SAK is the captured tag->sak.
 */
static void auth_trace_emit_anticoll(const picc_14a_tag_t *tag) {
    /* 1. REQA - 7 bits, reader→card */
    uint8_t reqa = PICC_REQIDL;
    auth_trace_store(&reqa, 7, false);

    /* 2. ATQA - 16 bits, card→reader */
    auth_trace_store(tag->atqa, 16, true);

    /* 3. Anticoll/SELECT cycles - one per cascade level */
    const uint8_t cascade_anticoll[3] = { PICC_ANTICOLL1, PICC_ANTICOLL2, PICC_ANTICOLL3 };
    uint8_t uid_pos = 0;
    for (uint8_t cl = 0; cl < tag->cascade; cl++) {
        bool is_last = (cl == (uint8_t)(tag->cascade - 1));

        /* Anticoll request: <SEL> 0x20 - 16 bits, reader→card */
        uint8_t anticoll[2] = { cascade_anticoll[cl], 0x20 };
        auth_trace_store(anticoll, 16, false);

        /* Anticoll response: CT||UID3 + BCC for non-last, or UID4 + BCC for last
         * with full UID inline. 5 bytes / 40 bits, card→reader. */
        uint8_t resp[5];
        if (is_last) {
            /* Last level - 4 bytes of UID at the end of tag->uid */
            memcpy(resp, &tag->uid[uid_pos], 4);
        } else {
            /* Cascading - CT (0x88) + 3 bytes UID */
            resp[0] = 0x88;
            memcpy(&resp[1], &tag->uid[uid_pos], 3);
            uid_pos += 3;
        }
        resp[4] = resp[0] ^ resp[1] ^ resp[2] ^ resp[3];  /* BCC */
        auth_trace_store(resp, 40, true);

        /* SELECT: <SEL> 0x70 + 5-byte CT/UID/BCC + 2-byte CRC = 9 bytes / 72 bits */
        uint8_t sel[9] = { cascade_anticoll[cl], 0x70 };
        memcpy(&sel[2], resp, 5);
        crc_14a_calculate(sel, 7, &sel[7]);
        auth_trace_store(sel, 72, false);

        /* SAK: 1 byte SAK + 2-byte CRC = 24 bits, card→reader.
         * Intermediate cascades: synthesize SAK=0x04 (cascade bit set, generic).
         * Last cascade: real tag->sak. */
        uint8_t sak_frame[3];
        sak_frame[0] = is_last ? tag->sak : 0x04;
        crc_14a_calculate(sak_frame, 1, &sak_frame[1]);
        auth_trace_store(sak_frame, 24, true);
    }

    /* 4. RATS / ATS - only if scan_auto did RATS and the tag responded */
    if (tag->ats_len > 0) {
        /* RATS request: 0xE0 0x40 + 2-byte CRC = 4 bytes / 32 bits, reader→card.
         * 0x40 = FSDI=4 (FSD=48), CID=0 - same as pcd_14a_reader_ats_request(). */
        uint8_t rats[4] = { PICC_RATS, 0x40 };
        crc_14a_calculate(rats, 2, &rats[2]);
        auth_trace_store(rats, 32, false);

        /* ATS response: ats_len bytes (CRC was stripped by rc522 layer) +
         * recomputed 2-byte CRC, card→reader. */
        if ((uint16_t)tag->ats_len + 2 <= 64) {
            uint8_t ats_frame[64];
            memcpy(ats_frame, tag->ats, tag->ats_len);
            crc_14a_calculate(ats_frame, tag->ats_len, &ats_frame[tag->ats_len]);
            auth_trace_store(ats_frame, (tag->ats_len + 2) * 8, true);
        }
    }
}

/* Software-side MIFARE Classic auth tap. Mirrors mf1_toolbox.c::authex() but
 * stores every TX/RX frame into the trace buffer instead of just returning a
 * status. Fixed reader nonce 12345678 is used (same as authex). */
static uint8_t auth_trace_do_auth(picc_14a_tag_t *tag, uint8_t type, uint8_t blockNo, const uint8_t *key6) {
    struct Crypto1State pcs = { 0, 0 };
    static const uint8_t nr[4] = { 0x12, 0x34, 0x56, 0x78 };  /* fixed reader nonce */
    uint8_t  par[8]            = { 0 };
    uint8_t  mf_nr_ar[8]       = { 0 };
    uint8_t  answer[8]         = { 0 };
    uint8_t  parity_resp[8]    = { 0 };
    uint16_t len               = 0;
    uint8_t  status;

    /* AUTH command frame: [type, blockNo, CRC, CRC] - 32 bits, reader→card */
    uint8_t auth_cmd[4] = { type, blockNo };
    crc_14a_calculate(auth_cmd, 2, &auth_cmd[2]);
    auth_trace_store(auth_cmd, 32, false);

    /* Send AUTH, expect 4-byte NT (plaintext on first auth). We use the same
     * primitive as authex's send_cmd() under the non-encrypted path. */
    pcd_14a_reader_bytes_transfer(PCD_TRANSCEIVE, auth_cmd, 4, answer, &len, U8ARR_BIT_LEN(answer));
    if (len != 32) {
        return STATUS_HF_ERR_STAT;  /* no NT - partial trace already in buffer */
    }

    /* Capture NT - 32 bits, card→reader */
    auth_trace_store(answer, 32, true);
    uint32_t nt = ((uint32_t)answer[0] << 24) | ((uint32_t)answer[1] << 16)
                  | ((uint32_t)answer[2] <<  8) |  (uint32_t)answer[3];

    /* Initialise Crypto1 with key (LSB-first, MIFARE convention) */
    uint64_t ui64Key = 0;
    for (int i = 0; i < 6; i++) ui64Key |= (uint64_t)key6[i] << ((5 - i) * 8);
    crypto1_init(&pcs, ui64Key);

    /* First auth: feed (nt ^ uid) as plaintext into the cipher */
    uint32_t uid32 = get_u32_tag_uid(tag);
    crypto1_word(&pcs, nt ^ uid32, 0);

    /* Encrypt NR + parity */
    for (int pos = 0; pos < 4; pos++) {
        mf_nr_ar[pos] = crypto1_byte(&pcs, nr[pos], 0) ^ nr[pos];
        par[pos]      = filter(pcs.odd) ^ oddparity8(nr[pos]);
    }
    /* Compute AR = prng_successor(nt, 32) and encrypt byte-by-byte */
    uint32_t nt_succ = prng_successor(nt, 32);
    for (int pos = 4; pos < 8; pos++) {
        nt_succ = prng_successor(nt_succ, 8);
        mf_nr_ar[pos] = crypto1_byte(&pcs, 0x00, 0) ^ (nt_succ & 0xFF);
        par[pos]      = filter(pcs.odd) ^ oddparity8(nt_succ & 0xFF);
    }

    /* Capture NR||AR (encrypted) - 64 bits, reader→card. Stored before the
     * actual transfer so we still have the trace if the transfer fails. */
    auth_trace_store(mf_nr_ar, 64, false);

    /* Send NR||AR with manual parity, expect 4-byte AT */
    pcd_14a_reader_bits_transfer(mf_nr_ar, 64, par, answer, parity_resp, &len, U8ARR_BIT_LEN(answer));
    if (len != 32) {
        return STATUS_MF_ERR_AUTH;  /* no AT - auth was rejected, partial trace */
    }

    /* Capture AT - 32 bits, card→reader (still encrypted on the wire) */
    auth_trace_store(answer, 32, true);

    /* Verify AT == prng_successor(nt, 64) ^ ks3 */
    uint32_t at_recv = ((uint32_t)answer[0] << 24) | ((uint32_t)answer[1] << 16)
                       | ((uint32_t)answer[2] <<  8) |  (uint32_t)answer[3];
    uint32_t ntpp    = prng_successor(nt_succ, 32) ^ crypto1_word(&pcs, 0, 0);
    status = (ntpp == at_recv) ? STATUS_HF_TAG_OK : STATUS_MF_ERR_AUTH;

    /* Auth state may be left armed in the RC522 - clear it for safety so
     * subsequent reader operations start clean. */
    pcd_14a_reader_mf1_unauth();
    return status;
}

static data_frame_tx_t *cmd_processor_hf14a_auth_trace(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    /* Payload: [type:1][block:1][key:6][timeout_ms_be16:2] = 10 bytes.
     * Backward-compatible short form [type:1][block:1][key:6] = 8 bytes still
     * accepted; default 5000ms. */
    uint32_t timeout_ms = 5000;
    if (length == 10) {
        timeout_ms = ((uint32_t)data[8] << 8) | data[9];
        if (timeout_ms == 0 || timeout_ms > 30000) timeout_ms = 5000;
    } else if (length != 8) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    uint8_t type    = data[0];
    uint8_t block   = data[1];
    uint8_t *key    = &data[2];
    if (type != PICC_AUTHENT1A && type != PICC_AUTHENT1B) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    m_auth_trace_len = 0;

    /* Step 1: poll for a tag in the field until present or timeout.
     * scan_auto internally tries twice with REQA; if no card is present
     * each attempt fails fast (~3-5 ms) and we back off briefly between
     * iterations to keep the WDT happy and avoid hammering the RC522.
     * The antenna is already on (before_hf_reader_run hook) and stays on
     * for the whole polling window - same behaviour as a desktop reader. */
    picc_14a_tag_t tag;
    uint8_t scan_status = STATUS_HF_TAG_NO;
    autotimer *p_at = bsp_obtain_timer(0);
    while (NO_TIMEOUT_1MS(p_at, timeout_ms)) {
        scan_status = pcd_14a_reader_scan_auto(&tag);
        if (scan_status == STATUS_HF_TAG_OK) {
            break;
        }
        /* 50 ms back-off between attempts - yields to USB/BLE main loop
         * and keeps the WDT fed (timeout is 5000 ms). */
        for (int i = 0; i < 50; i++) {
            bsp_delay_ms(1);
            bsp_wdt_feed();
        }
    }
    bsp_return_timer(p_at);

    if (scan_status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, STATUS_HF_TAG_NO, 0, NULL);
    }

    /* Step 2: synthesize the wire frames that scan_auto just produced */
    auth_trace_emit_anticoll(&tag);

    /* Step 3: perform the auth, tapping every TX/RX into the same buffer */
    uint8_t auth_status = auth_trace_do_auth(&tag, type, block, key);

    /* Always return the buffer - even on auth failure, the partial trace is
     * useful for diagnosing why (wrong key vs. wrong block vs. no NT etc.). */
    if (m_auth_trace_len == 0) {
        return data_frame_make(cmd, auth_status, 0, NULL);
    }
    return data_frame_make(cmd, auth_status, m_auth_trace_len, m_auth_trace_buf);
}

#define HF_SNIFF_BUF_SIZE   3800   /* leave room for USB framing */
#define HF_SNIFF_MAX_FRAMES  200

static uint8_t  m_sniff_buf[HF_SNIFF_BUF_SIZE];
static uint16_t m_sniff_buf_len = 0;
static volatile bool m_sniff_active = false;
static uint16_t m_sniff_cb_count = 0;   /* debug: total callback invocations */
static bool     m_sniff_timed = false;

static void hf14a_sniff_u32(uint32_t value) {
    m_sniff_buf[m_sniff_buf_len++] = (uint8_t)(value >> 24);
    m_sniff_buf[m_sniff_buf_len++] = (uint8_t)(value >> 16);
    m_sniff_buf[m_sniff_buf_len++] = (uint8_t)(value >> 8);
    m_sniff_buf[m_sniff_buf_len++] = (uint8_t)value;
}

/* Encode one frame into m_sniff_buf.
 * Format: [szBits_be16][data...]
 * Bit 15 of szBits: 0 = reader→card (RX), 1 = card→reader (TX).
 * Real szBits always < 512 so bit15 is always free in genuine frames.
 * Timed v1 adds start/duration (be32 timer ticks) after the header, and uses
 * bit 14 to say that parity bits are present in the stored data. */
static void hf14a_sniff_store(const uint8_t *data, uint16_t szBits, bool is_tx,
                               uint32_t start, uint32_t duration) {
    uint16_t szBytes = (szBits + 7) / 8;
    if (m_sniff_buf_len + (m_sniff_timed ? 10 : 2) + szBytes > HF_SNIFF_BUF_SIZE) return;
    uint16_t hdr = szBits | (is_tx ? 0x8000u : 0x0000u);
    if (m_sniff_timed && szBits >= 9 &&
        ((!is_tx && !NFC_TAG_14A_RX_PARITY_AUTO_DEL_ENABLE) ||
         (is_tx && !(NRF_NFCT->TXD.FRAMECONFIG & NFCT_TXD_FRAMECONFIG_PARITY_Msk)))) {
        hdr |= 0x4000u;
    }
    m_sniff_buf[m_sniff_buf_len++] = (hdr >> 8) & 0xFF;
    m_sniff_buf[m_sniff_buf_len++] =  hdr        & 0xFF;
    if (m_sniff_timed) {
        hf14a_sniff_u32(start);
        hf14a_sniff_u32(duration);
    }
    memcpy(&m_sniff_buf[m_sniff_buf_len], data, szBytes);
    m_sniff_buf_len += szBytes;
}

static void hf14a_sniff_frame_cb(const uint8_t *data, uint16_t szBits) {
    m_sniff_cb_count++;   /* count even if buffer full or inactive */
    if (!m_sniff_active) return;
    hf14a_sniff_store(data, szBits, false, 0, 0);  /* reader→card */
}

static void hf14a_sniff_tx_frame_cb(const uint8_t *data, uint16_t szBits) {
    if (!m_sniff_active) return;
    hf14a_sniff_store(data, szBits, true, 0, 0);   /* card→reader */
}

static void hf14a_sniff_timed_frame_cb(const uint8_t *data, uint16_t szBits,
                                      bool is_tx, uint32_t start, uint32_t duration) {
    if (m_sniff_active) hf14a_sniff_store(data, szBits, is_tx, start, duration);
}

static data_frame_tx_t *cmd_processor_hf14a_sniff(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    /* Optional 2-byte big-endian timeout in ms (default 5000ms) */
    uint32_t timeout_ms = 5000;
    if (length >= 2) {
        timeout_ms = ((uint32_t)data[0] << 8) | data[1];
        if (timeout_ms == 0 || timeout_ms > 30000) timeout_ms = 5000;
    }

    /* Reload active slot data before sniffing.
     * The NFCT anti-collision response is built from m_tag_information which
     * points into the shared tag data buffer. After a slot switch the buffer
     * may still contain the previous slot's UID if the FDS async load has not
     * completed. A forced reload here ensures the correct UID is presented
     * during the sniff session.
     * A short settle delay follows to allow the reload to complete before
     * the first field detection can trigger the anti-collision path. */
    tag_emulation_load_data();
    bsp_delay_ms(100);

    /* Install sniff callback into the already-running tag emulation stack.
     * Do NOT call tag_mode_enter() or sense_switch() here - those reinit
     * NFCT and wipe the anti-collision data, breaking the emulation.
     * The device must already be in emulator mode (hw mode --emulator)
     * with a slot active before running this command. */
    m_sniff_buf_len = 0;
    m_sniff_cb_count = 0;
    m_sniff_timed = false;
    /* A third request byte opts into v1 timing. Two-byte requests retain the
     * original wire format; older firmware simply ignores the extra byte.
     * A zero bit count cannot begin a legacy frame, so the prefix is unambiguous. */
    if (length >= 3 && data[2] == 1) {
        const uint8_t prefix[] = {0, 0, 'H', 'F', 1};
        memcpy(m_sniff_buf, prefix, sizeof(prefix));
        m_sniff_buf_len = sizeof(prefix);
        m_sniff_timed = nfc_tag_14a_start_timed_sniff(hf14a_sniff_timed_frame_cb);
        if (!m_sniff_timed) m_sniff_buf_len = 0;
    }
    m_sniff_active = true;
    /* passive mode intentionally disabled: CU acts as the card so it must
     * respond normally to the reader (ATQA/UID/SAK). TX sniff captures responses. */
    if (!m_sniff_timed) {
        nfc_tag_14a_set_sniff_cb(hf14a_sniff_frame_cb);
        nfc_tag_14a_set_tx_sniff_cb(hf14a_sniff_tx_frame_cb);
    }

    /* Wait for duration, yielding each ms so USB stack stays alive.
     * Feed watchdog every iteration - WDT timeout is 5000ms and the
     * main loop cannot feed it while we are blocking here. */
    autotimer *p_at = bsp_obtain_timer(0);
    while (NO_TIMEOUT_1MS(p_at, timeout_ms)) {
        bsp_delay_ms(1);
        bsp_wdt_feed();
    }
    bsp_return_timer(p_at);

    /* Remove callback and restore normal sense state */
    m_sniff_active = false;
    nfc_tag_14a_stop_timed_sniff();
    /* (passive mode was not enabled, nothing to restore) */
    nfc_tag_14a_clear_sniff_cb();
    nfc_tag_14a_clear_tx_sniff_cb();
    tag_emulation_sense_run();  /* restore slot-based sense state */

    if (m_sniff_buf_len == (m_sniff_timed ? 5 : 0)) {
        return data_frame_make(cmd, STATUS_HF_TAG_NO, 0, NULL);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, m_sniff_buf_len, m_sniff_buf);
}

/* ========================================================================
 * HF14A-4 ISO14443-4 T=CL emulation commands (6000-range)
 * ======================================================================== */

/**
 * HF14A-4 APDU recv - non-blocking poll.
 * Returns STATUS_SUCCESS + APDU bytes if one is pending, STATUS_HF_TAG_NO otherwise.
 */
static data_frame_tx_t *cmd_processor_hf14a_4_apdu_recv(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    static uint8_t apdu_buf[NFC_14A_4_MAX_APDU];
    uint16_t apdu_len = 0;
    extern bool nfc_tag_14a_4_get_pending_apdu(uint8_t *buf, uint16_t *length);
    if (nfc_tag_14a_4_get_pending_apdu(apdu_buf, &apdu_len)) {
        return data_frame_make(cmd, STATUS_SUCCESS, apdu_len, apdu_buf);
    }
    return data_frame_make(cmd, STATUS_HF_TAG_NO, 0, NULL);
}

/**
 * HF14A-4 APDU send - push a response for the next WTX-waiting I-block.
 * payload: len_be16(2) + resp_bytes
 */
static data_frame_tx_t *cmd_processor_hf14a_4_apdu_send(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    extern void nfc_tag_14a_4_set_response(const uint8_t *data, uint16_t length);
    if (length < 2) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint16_t resp_len = ((uint16_t)data[0] << 8) | data[1];
    if (resp_len > NFC_14A_4_MAX_APDU || length < 2 + resp_len)
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    nfc_tag_14a_4_set_response(&data[2], resp_len);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

/**
 * HF14A-4 set anti-collision data (UID/ATQA/SAK/ATS).
 * payload: uid_len(1) uid(n) atqa(2) sak(1) ats_len(1) ats(m)
 */
static data_frame_tx_t *cmd_processor_hf14a_4_set_anti_coll(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 1 || !is_valid_uid_size(data[0]) ||
            length < 1 + data[0] + 2 + 1 + 1 ||
            length < 1 + data[0] + 2 + 1 + 1 + data[1 + data[0] + 2 + 1]) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }
    nfc_tag_14a_coll_res_reference_t *info = get_coll_res_data(true);
    if (info == NULL) return data_frame_make(cmd, STATUS_HF_TAG_NO, 0, NULL);
    uint16_t offset = 0;
    *(info->size) = (nfc_tag_14a_uid_size)data[offset];
    offset++;
    memcpy(info->uid,  &data[offset], *(info->size));
    offset += *(info->size);
    memcpy(info->atqa, &data[offset], 2);
    offset += 2;
    info->sak[0]      = data[offset];
    offset++;
    info->ats->length = data[offset];
    offset++;
    memcpy(info->ats->data, &data[offset], info->ats->length);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

/**
 * HF14A-4 add static APDU response pair (pre-load before hw mode -e).
 * payload: cmd_len(1) cmd(n) resp_len(1) resp(m)
 * If cmd_len==0, clears all static responses.
 */
static data_frame_tx_t *cmd_processor_hf14a_4_static_resp(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length == 0) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint8_t cmd_len = data[0];
    if (cmd_len == 0) {
        nfc_tag_14a_4_clear_static_responses();
        return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
    }
    if (length < (uint16_t)(1 + cmd_len + 2)) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    /* resp_len is 2 bytes big-endian to support responses > 255 bytes */
    uint16_t resp_len = ((uint16_t)data[1 + cmd_len] << 8) | data[2 + cmd_len];
    if (length < (uint16_t)(1 + cmd_len + 2 + resp_len)) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    nfc_tag_14a_4_add_static_response(&data[1], cmd_len, &data[3 + cmd_len], (uint8_t)resp_len);
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

static data_frame_tx_t *cmd_processor_hf14a_4_slot_static_resp(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length < 2 || data[0] >= TAG_MAX_SLOT_NUM) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint8_t slot = data[0];
    uint8_t cmd_len = data[1];
    tag_specific_type_t tag_hf = TAG_TYPE_UNDEFINED;
    tag_data_buffer_t *buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, false);
    if (buffer == NULL || tag_hf != TAG_TYPE_HF14A_4) {
        return data_frame_make(cmd, STATUS_INVALID_SLOT_TYPE, 0, NULL);
    }
    if (cmd_len == 0) {
        buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, true);
        if (slot == tag_emulation_get_slot()) {
            nfc_tag_14a_4_clear_static_responses();
        } else {
            ((nfc_tag_14a_4_information_t *)buffer->buffer)->static_resp_count = 0;
        }
        return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
    }
    if (length < (uint16_t)(2 + cmd_len + 2)) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    uint16_t resp_len = ((uint16_t)data[2 + cmd_len] << 8) | data[3 + cmd_len];
    if (length < (uint16_t)(2 + cmd_len + 2 + resp_len)) return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    if (slot == tag_emulation_get_slot()) {
        nfc_tag_14a_4_add_static_response(&data[2], cmd_len, &data[4 + cmd_len], resp_len);
    } else {
        nfc_tag_14a_4_information_t *info = (nfc_tag_14a_4_information_t *)buffer->buffer;
        if (info->static_resp_count >= NFC_14A_4_MAX_STATIC_RESPONSES || resp_len > NFC_14A_4_MAX_STATIC_RESP_LEN) {
            return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
        }
        buffer = tag_emulation_get_slot_hf_buffer(slot, &tag_hf, true);
        info = (nfc_tag_14a_4_information_t *)buffer->buffer;
        uint8_t clen = cmd_len > NFC_14A_4_MAX_STATIC_CMD_LEN ? NFC_14A_4_MAX_STATIC_CMD_LEN : cmd_len;
        nfc_tag_14a_4_static_response_t *e = &info->static_resp[info->static_resp_count++];
        e->cmd_len = clen;
        e->resp_len = (uint8_t)resp_len;
        memcpy(e->cmd, &data[2], clen);
        memcpy(e->resp, &data[4 + cmd_len], resp_len);
    }
    return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
}

/**
 * HF14A scan keeping field alive after completion - identical to hf14a_scan
 * but registered without after_hf_reader_run so the field stays on and the
 * card remains in T=CL state for subsequent hf14a_raw APDU calls.
 */
static data_frame_tx_t *cmd_processor_hf14a_scan_keep(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    picc_14a_tag_t taginfo;
    status = pcd_14a_reader_scan_auto(&taginfo);
    if (status != STATUS_HF_TAG_OK) {
        return data_frame_make(cmd, status, 0, NULL);
    }
    uint8_t payload[1 + sizeof(taginfo.uid) + sizeof(taginfo.atqa) + sizeof(taginfo.sak) + 1 + 254];
    uint16_t offset = 0;
    payload[offset++] = taginfo.uid_len;
    memcpy(&payload[offset], taginfo.uid, taginfo.uid_len);
    offset += taginfo.uid_len;
    memcpy(&payload[offset], taginfo.atqa, sizeof(taginfo.atqa));
    offset += sizeof(taginfo.atqa);
    payload[offset++] = taginfo.sak;
    payload[offset++] = taginfo.ats_len;
    memcpy(&payload[offset], taginfo.ats, taginfo.ats_len);
    offset += taginfo.ats_len;
    return data_frame_make(cmd, STATUS_HF_TAG_OK, offset, payload);
}


/**
 * HF14A-4 reader APDU - activate field, select card (with RATS), send one
 * ISO14443-4 T=CL APDU, return the response, keep field alive.
 *
 * This performs the full select+RATS+APDU sequence in a single firmware call,
 * avoiding the USB round-trip gap that would cause the card to lose power.
 *
 * payload: apdu_bytes (raw APDU, no PCB wrapping needed - added here)
 * returns: raw APDU response bytes (PCB stripped)
 */
static data_frame_tx_t *cmd_processor_hf14a_4_reader_apdu(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    if (length == 0 || length > 61) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    uint8_t resp_buf[64];    /* RC522 FIFO per chain block */
    uint8_t resp_chain[512]; /* reassembled chained response */
    uint16_t resp_chain_len = 0;
    uint16_t resp_bits = 0;

    /* Step 1: cycle field briefly to return card to IDLE state, then
     * do full select + RATS via scan_auto. This is needed because the card
     * may be in T=CL active state from a previous APDU exchange and won't
     * respond to REQA/WUPA until powered off. */
    pcd_14a_reader_antenna_off();
    bsp_delay_ms(5);
    pcd_14a_reader_reset();
    pcd_14a_reader_antenna_on();
    bsp_delay_ms(8);

    pcd_14a_reader_timeout_set(200);
    picc_14a_tag_t taginfo;
    status = pcd_14a_reader_scan_auto(&taginfo);
    if (status != STATUS_HF_TAG_OK) {
        pcd_14a_reader_timeout_set(DEF_COM_TIMEOUT);
        uint8_t dbg[2] = {0x01, status};
        return data_frame_make(cmd, STATUS_HF_TAG_NO, 2, dbg);
    }
    NRF_LOG_INFO("14A4_READER_APDU: scan_auto OK sak=%02x ats_len=%d",
                 taginfo.sak, taginfo.ats_len);

    /* Step 3: wrap APDU in I-block (PCB=0x02) and send */
    uint8_t frame_buf[64];
    frame_buf[0] = 0x02;  /* PCB: I-block, block_num=0, no CID, no NAD */
    memcpy(&frame_buf[1], data, length);
    crc_14a_append(frame_buf, length + 1);
    uint8_t frame_len = length + 1 + 2;

    NRF_LOG_INFO("14A4_READER_APDU: sending I-block, frame_len=%d", frame_len);

    pcd_14a_reader_timeout_set(600);
    resp_bits = 0;
    status = pcd_14a_reader_bytes_transfer(PCD_TRANSCEIVE,
                                           frame_buf, frame_len, resp_buf, &resp_bits, U8ARR_BIT_LEN(resp_buf));
    pcd_14a_reader_timeout_set(DEF_COM_TIMEOUT);

    NRF_LOG_INFO("14A4_READER_APDU: APDU transfer status=%d resp_bits=%d", status, resp_bits);

    if (status != STATUS_HF_TAG_OK || resp_bits < 8) {
        uint8_t dbg[6] = {0x03, status, (uint8_t)frame_len,
                          frame_buf[0], frame_buf[1], frame_buf[2]
                         };
        return data_frame_make(cmd, STATUS_HF_TAG_NO, 6, dbg);
    }

    uint8_t resp_bytes = resp_bits / 8;
    if (resp_bytes < 3) {
        uint8_t dbg[2] = {0x04, resp_bytes};
        return data_frame_make(cmd, STATUS_HF_ERR_CRC, 2, dbg);
    }

    /* Verify first block CRC and begin chaining reassembly */
    uint8_t crc_calc[2];
    crc_14a_calculate(resp_buf, resp_bytes - 2, crc_calc);
    if (resp_buf[resp_bytes - 2] != crc_calc[0] || resp_buf[resp_bytes - 1] != crc_calc[1]) {
        return data_frame_make(cmd, STATUS_HF_ERR_CRC, resp_bytes, resp_buf);
    }

    /* Copy data portion (strip PCB + CRC), then handle chaining */
    uint8_t resp_pcb = resp_buf[0];
    uint8_t dlen = resp_bytes - 3; /* subtract PCB(1) + CRC(2) */
    if (dlen > 0 && resp_chain_len + dlen < sizeof(resp_chain)) {
        memcpy(&resp_chain[resp_chain_len], &resp_buf[1], dlen);
        resp_chain_len += dlen;
    }

    /* A card that splits a long answer sets the chaining bit, 0x10 (PCB_CHAIN in
     * nfc_14a_4.c), in every block but the last. */
    while (resp_pcb & 0x10) {
        /* An R(ACK) asks the card for its next block. The R(ACK) carries that
         * block's number (the received block number, inverted). */
        uint8_t rack = 0xA2 | ((resp_pcb & 0x01) ^ 1);
        uint8_t rack_frame[3];
        rack_frame[0] = rack;
        crc_14a_append(rack_frame, 1);
        resp_bits = 0;
        pcd_14a_reader_timeout_set(600);
        status = pcd_14a_reader_bytes_transfer(PCD_TRANSCEIVE,
                                               rack_frame, 3, resp_buf, &resp_bits, U8ARR_BIT_LEN(resp_buf));
        pcd_14a_reader_timeout_set(DEF_COM_TIMEOUT);
        if (status != STATUS_HF_TAG_OK || resp_bits < 24) break;
        resp_bytes = resp_bits / 8;
        crc_14a_calculate(resp_buf, resp_bytes - 2, crc_calc);
        if (resp_buf[resp_bytes - 2] != crc_calc[0] || resp_buf[resp_bytes - 1] != crc_calc[1]) break;
        resp_pcb = resp_buf[0];
        dlen = resp_bytes - 3;
        if (dlen > 0 && resp_chain_len + dlen < sizeof(resp_chain)) {
            memcpy(&resp_chain[resp_chain_len], &resp_buf[1], dlen);
            resp_chain_len += dlen;
        }
    }

    return data_frame_make(cmd, STATUS_HF_TAG_OK, resp_chain_len, resp_chain);
}

/* -----------------------------------------------------------------------
 * Shared RC522 T=CL adapter + persistent ISO 14443-4 session (cmd 2901)
 * ----------------------------------------------------------------------- */
#define HF14A_4_SESSION_VERSION     1u
#define HF14A_4_SESSION_OP_OPEN     1u
#define HF14A_4_SESSION_OP_EXCHANGE 2u
#define HF14A_4_SESSION_OP_CLOSE    3u
#define HF14A_4_SESSION_IDLE_MS     15000u

typedef enum {
    HF14A_4_TRANSPORT_NONE = 0,
    HF14A_4_TRANSPORT_USB  = 1,
    HF14A_4_TRANSPORT_BLE  = 2,
} hf14a_4_transport_t;

static struct {
    bool                 active;
    uint8_t              session_id;
    uint8_t              next_session_id;
    hf14a_4_transport_t  owner;
    uint32_t             last_activity_ticks;
    hf14a_tcl_state_t    tcl;
} m_hf14a_4_session = { .next_session_id = 1u };

static hf14a_4_transport_t current_transport_owner(void) {
    if (is_usb_working()) return HF14A_4_TRANSPORT_USB;
    if (is_nus_working()) return HF14A_4_TRANSPORT_BLE;
    return HF14A_4_TRANSPORT_NONE;
}

static uint8_t rc522_tcl_xfer_(
    void *ctx,
    const uint8_t *tx, uint8_t tx_len,
    uint8_t *rx, uint16_t rx_max, uint16_t *rx_len,
    uint16_t timeout_ms) {
    (void)ctx;
    write_register_single(ComIrqReg, 0x7F);
    pcd_14a_reader_timeout_set(timeout_ms);
    uint16_t rbits = 0;
    uint8_t st = pcd_14a_reader_bytes_transfer(
        PCD_TRANSCEIVE, (uint8_t *)tx, tx_len, rx, &rbits, (uint16_t)(rx_max * 8u));
    pcd_14a_reader_timeout_set(DEF_COM_TIMEOUT);
    if (st != STATUS_HF_TAG_OK) {
        *rx_len = 0u;
        return st;
    }
    if ((rbits & 7u) != 0u) {
        *rx_len = 0u;
        return STATUS_HF_ERR_STAT;
    }
    *rx_len = rbits / 8u;
    return STATUS_HF_TAG_OK;
}

static void rc522_tcl_crc_(const uint8_t *data, uint16_t len, uint8_t out_crc[2]) {
    crc_14a_calculate((uint8_t *)data, len, out_crc);
}

void hf14a_4_session_reset(bool turn_off_field) {
    if (m_hf14a_4_session.active) {
        if (turn_off_field && get_device_mode() == DEVICE_MODE_READER) {
            hf14a_tcl_deselect(rc522_tcl_xfer_, rc522_tcl_crc_, NULL);
            pcd_14a_reader_antenna_off();
        }
        m_hf14a_4_session.active = false;
        m_hf14a_4_session.session_id = 0u;
        m_hf14a_4_session.owner = HF14A_4_TRANSPORT_NONE;
    }
}

void hf14a_4_session_process(void) {
    if (!m_hf14a_4_session.active) {
        return;
    }
    if (get_device_mode() != DEVICE_MODE_READER) {
        hf14a_4_session_reset(false);
        return;
    }
    hf14a_4_transport_t current = current_transport_owner();
    if (current == HF14A_4_TRANSPORT_NONE || current != m_hf14a_4_session.owner) {
        hf14a_4_session_reset(true);
        return;
    }
    uint32_t now = app_timer_cnt_get();
    if (app_timer_cnt_diff_compute(now, m_hf14a_4_session.last_activity_ticks) >= APP_TIMER_TICKS(HF14A_4_SESSION_IDLE_MS)) {
        hf14a_4_session_reset(true);
    }
}

static data_frame_tx_t *cmd_processor_hf14a_4_session(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    (void)status;
    static uint8_t resp_buf[NETDATA_MAX_DATA_LENGTH];

    if (length < 2u || data[0] != HF14A_4_SESSION_VERSION) {
        return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
    }

    uint8_t op = data[1];
    hf14a_4_transport_t owner = current_transport_owner();

    if (op == HF14A_4_SESSION_OP_OPEN) {
        hf14a_4_session_reset(false);
        pcd_14a_reader_antenna_off();
        bsp_delay_ms(5);
        pcd_14a_reader_reset();
        pcd_14a_reader_antenna_on();
        bsp_delay_ms(8);

        pcd_14a_reader_timeout_set(200);
        picc_14a_tag_t taginfo;
        memset(&taginfo, 0, sizeof(taginfo));
        uint8_t st = pcd_14a_reader_scan_auto(&taginfo);
        pcd_14a_reader_timeout_set(DEF_COM_TIMEOUT);
        if (st != STATUS_HF_TAG_OK) {
            pcd_14a_reader_antenna_off();
            return data_frame_make(cmd, st, 0, NULL);
        }
        if ((taginfo.sak & 0x20u) == 0u || taginfo.ats_len == 0u) {
            pcd_14a_reader_antenna_off();
            return data_frame_make(cmd, STATUS_HF_ERR_ATS, 0, NULL);
        }

        uint8_t sid = m_hf14a_4_session.next_session_id++;
        if (m_hf14a_4_session.next_session_id == 0u) {
            m_hf14a_4_session.next_session_id = 1u;
        }
        m_hf14a_4_session.active = true;
        m_hf14a_4_session.session_id = sid;
        m_hf14a_4_session.owner = owner;
        m_hf14a_4_session.last_activity_ticks = app_timer_cnt_get();
        hf14a_tcl_init(&m_hf14a_4_session.tcl, taginfo.ats, taginfo.ats_len, HF14A_TCL_RC522_FIFO_MAX);

        uint16_t pos = 0u;
        resp_buf[pos++] = HF14A_4_SESSION_VERSION;
        resp_buf[pos++] = sid;
        resp_buf[pos++] = taginfo.uid_len;
        memcpy(&resp_buf[pos], taginfo.uid, taginfo.uid_len);
        pos += taginfo.uid_len;
        resp_buf[pos++] = taginfo.atqa[0];
        resp_buf[pos++] = taginfo.atqa[1];
        resp_buf[pos++] = taginfo.sak;
        resp_buf[pos++] = taginfo.ats_len;
        memcpy(&resp_buf[pos], taginfo.ats, taginfo.ats_len);
        pos += taginfo.ats_len;
        return data_frame_make(cmd, STATUS_HF_TAG_OK, pos, resp_buf);
    }

    if (op == HF14A_4_SESSION_OP_EXCHANGE) {
        if (length < 4u) {
            return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
        }
        uint8_t sid = data[2];
        if (!m_hf14a_4_session.active || m_hf14a_4_session.session_id != sid ||
            (m_hf14a_4_session.owner != HF14A_4_TRANSPORT_NONE && m_hf14a_4_session.owner != owner)) {
            return data_frame_make(cmd, STATUS_STATE_CONFLICT, 0, NULL);
        }

        uint16_t apdu_len = length - 3u;
        uint16_t out_len = 0u;
        resp_buf[0] = HF14A_4_SESSION_VERSION;
        resp_buf[1] = sid;
        uint8_t st = hf14a_tcl_transceive(
            &m_hf14a_4_session.tcl,
            rc522_tcl_xfer_,
            rc522_tcl_crc_,
            NULL,
            &data[3], apdu_len,
            &resp_buf[2], (uint16_t)(sizeof(resp_buf) - 2u), &out_len);
        if (st != STATUS_HF_TAG_OK) {
            hf14a_4_session_reset(false);
            pcd_14a_reader_antenna_off();
            return data_frame_make(cmd, st, 0, NULL);
        }
        m_hf14a_4_session.last_activity_ticks = app_timer_cnt_get();
        return data_frame_make(cmd, STATUS_HF_TAG_OK, (uint16_t)(out_len + 2u), resp_buf);
    }

    if (op == HF14A_4_SESSION_OP_CLOSE) {
        if (length < 3u) {
            return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
        }
        uint8_t sid = data[2];
        if (m_hf14a_4_session.active && (sid == 0u || m_hf14a_4_session.session_id == sid)) {
            hf14a_4_session_reset(true);
        } else if (sid == 0u) {
            pcd_14a_reader_antenna_off();
        }
        return data_frame_make(cmd, STATUS_SUCCESS, 0, NULL);
    }

    return data_frame_make(cmd, STATUS_PAR_ERR, 0, NULL);
}

/* -----------------------------------------------------------------------
 * tcl_apdu_: ISO 14443-4 APDU helper used by cmd_processor_hf14a_4_emv_scan.
 * Delegates to the shared hf14a_tcl_transceive implementation.
 * ----------------------------------------------------------------------- */
static bool tcl_apdu_(
    const uint8_t *apdu, uint8_t apdu_sz,
    uint8_t **rdata_ptr, uint16_t *rlen_ptr,
    uint8_t *abuf, uint8_t *rbuf, uint8_t *chain_buf,
    uint16_t *rbits_p, uint8_t *blk_p) {
    (void)abuf;
    (void)rbuf;
    (void)rbits_p;
    hf14a_tcl_state_t st = {
        .block_num = (uint8_t)(*blk_p & 0x01u),
        .max_tx_inf = HF14A_TCL_RC522_FIFO_MAX - 3u,
        .fsc = HF14A_TCL_RC522_FIFO_MAX,
    };
    uint16_t out_len = 0u;
    uint8_t rc = hf14a_tcl_transceive(
        &st, rc522_tcl_xfer_, rc522_tcl_crc_, NULL,
        apdu, apdu_sz, chain_buf, 512u, &out_len);
    *blk_p = st.block_num;
    *rdata_ptr = chain_buf;
    *rlen_ptr = out_len;
    return rc == STATUS_HF_TAG_OK && out_len > 0u;
}

/**
 * HF14A-4 EMV scan - complete EMV card read in a single firmware call.
 *
 * Performs: field cycle → scan_auto (select+RATS) → PPSE → SELECT AID →
 * GPO → READ RECORDs, all without returning to the host between APDUs.
 *
 * Response format (packed, little-endian lengths):
 *   tag_info:    uid_len(1) uid(n) atqa(2) sak(1) ats_len(1) ats(m)
 *   num_apdus(1)
 *   for each APDU pair:
 *     cmd_len(1) cmd(n) resp_len(2 LE) resp(m)
 *
 * Returns STATUS_HF_TAG_NO if card not found.
 * Returns STATUS_HF_TAG_OK with packed data on success (partial data if
 * some APDUs fail - num_apdus reflects how many completed).
 */
static data_frame_tx_t *cmd_processor_hf14a_4_emv_scan(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    static uint8_t out[NETDATA_MAX_DATA_LENGTH];
    uint16_t out_len = 0;

    /* ---- helpers -------------------------------------------------- */
    static uint8_t  abuf[64];   /* TX frame: PCB + APDU + CRC */
    static uint8_t  rbuf[270];  /* single-frame receive buffer: up to 256 bytes data + PCB + CRC + slack (FSDI=8 → FSD=256) */
    static uint8_t  chain_buf[512]; /* reassembled chained response */
    uint16_t rbits;
    uint8_t  blk = 0;  /* alternating block number */

    /* SEND_APDU: thin wrapper that calls the static tcl_apdu_ helper. */
#define SEND_APDU(ap, asz, rd, rl)         tcl_apdu_((ap),(asz),(rd),(rl),abuf,rbuf,chain_buf,&rbits,&blk)



    /* Append a cmd+resp pair to out buffer */
#define APPEND_PAIR(cmd_ptr, cmd_sz, resp_ptr, resp_sz) do {         if (out_len + 1 + (cmd_sz) + 2 + (resp_sz) < NETDATA_MAX_DATA_LENGTH) {             out[out_len++] = (uint8_t)(cmd_sz);             memcpy(&out[out_len], (cmd_ptr), (cmd_sz)); out_len += (cmd_sz);             out[out_len++] = (uint8_t)((resp_sz) & 0xFF);             out[out_len++] = (uint8_t)((resp_sz) >> 8);             memcpy(&out[out_len], (resp_ptr), (resp_sz)); out_len += (resp_sz);         }     } while(0)

    /* ---- Step 1: scan_auto ----------------------------------------- */
    bsp_delay_ms(10);
    static picc_14a_tag_t tag;
    memset(&tag, 0, sizeof(tag));
    status = pcd_14a_reader_scan_auto(&tag);
    if (status != STATUS_HF_TAG_OK) {
        bsp_delay_ms(20);
        memset(&tag, 0, sizeof(tag));
        status = pcd_14a_reader_scan_auto(&tag);
        if (status != STATUS_HF_TAG_OK) {
            return data_frame_make(cmd, STATUS_HF_TAG_NO, 0, NULL);
        }
    }

    /* After scan_auto completes RATS, give the RC522 time to settle.
     * The hf14a_scan_keep + hf14a_raw path works because the USB round-trip
     * (~2ms) gives the RC522 time to exit its post-receive state before
     * the next transceive. Replicate that delay here. */
    bsp_delay_ms(5);

    /* ---- Clear RC522 stale state after RATS ----------------------- */
    /* After scan_auto+RATS, CommandReg=0x0C (PCD_TRANSCEIVE) and
     * ComIrqReg=0x64 (RxIRq+TxIRq+b6 set). bytes_transfer's wait loop
     * reads ComIrqReg immediately after StartSend - if RxIRq is already
     * set it exits before the PPSE frame is even transmitted.
     *
     * Fix sequence:
     * 1. Idle the RC522 - stops active TRANSCEIVE state
     * 2. Wait for CommandReg to confirm idle (RC522 state machine settles)
     * 3. Clear all ComIrqReg interrupt flags
     * 4. Flush FIFO and clear StartSend bit */
    write_register_single(CommandReg, PCD_IDLE);
    /* Spin until CommandReg confirms idle (usually immediate) */
    {
        uint16_t _w = 0;
        while ((read_register_single(CommandReg) & 0x0F) != PCD_IDLE && _w++ < 1000);
    }
    write_register_single(ComIrqReg,  0x7F);          /* clear ALL IRQ flags */
    set_register_mask(FIFOLevelReg,   0x80);          /* flush FIFO */
    clear_register_mask(BitFramingReg, 0x80);         /* clear StartSend */

    /* ---- Pack tag info ------------------------------------------- */
    out[out_len++] = tag.uid_len;
    memcpy(&out[out_len], tag.uid, tag.uid_len);
    out_len += tag.uid_len;
    memcpy(&out[out_len], tag.atqa, 2);
    out_len += 2;
    out[out_len++] = tag.sak;
    out[out_len++] = tag.ats_len;
    memcpy(&out[out_len], tag.ats, tag.ats_len);
    out_len += tag.ats_len;

    /* Placeholder for num_apdus - fill in at end */
    uint16_t num_apdus_offset = out_len;
    out[out_len++] = 0;
    uint8_t num_apdus = 0;

    pcd_14a_reader_timeout_set(600);

    /* ---- Step 2: SELECT PPSE ------------------------------------- */
    static const uint8_t ppse_cmd[] = {
        0x00, 0xA4, 0x04, 0x00, 0x0E,
        0x32, 0x50, 0x41, 0x59, 0x2E, 0x53, 0x59, 0x53, 0x2E,
        0x44, 0x44, 0x46, 0x30, 0x31, 0x00
    };
    uint8_t *ppse_resp = NULL;
    uint16_t ppse_rlen = 0;
    {
        bool _ppse_ok = SEND_APDU(ppse_cmd, sizeof(ppse_cmd), &ppse_resp, &ppse_rlen);
        if (!_ppse_ok) {
            goto done;
        }
    }
    APPEND_PAIR(ppse_cmd, sizeof(ppse_cmd), ppse_resp, ppse_rlen);
    num_apdus++;

    /* ---- Re-establish T=CL after PPSE ----------------------------
     * The PPSE exchange leaves the RC522 in an unknown internal state.
     * Rather than trying to clear it piecemeal, do a full reset:
     * turn the field off briefly, rescan the card, re-run RATS.
     * This guarantees a clean RC522 state before SELECT AID.
     * blk resets to 0 because a new T=CL session starts after RATS. */
    pcd_14a_reader_antenna_off();
    bsp_delay_ms(10);
    {
        picc_14a_tag_t tag2;
        pcd_14a_reader_reset();
        pcd_14a_reader_antenna_on();
        bsp_delay_ms(8);
        if (pcd_14a_reader_scan_auto(&tag2) != STATUS_HF_TAG_OK) goto done;
    }
    blk = 0;   /* new T=CL session: block number restarts at 0 */

    /* ---- Extract first AID from PPSE ----------------------------- */
    uint8_t aid[16];
    uint8_t aid_len = 0;
    for (uint8_t i = 0; i + 1 < ppse_rlen; i++) {
        if (ppse_resp[i] == 0x4F && ppse_resp[i + 1] > 0 && ppse_resp[i + 1] <= 16) {
            aid_len = ppse_resp[i + 1];
            memcpy(aid, &ppse_resp[i + 2], aid_len);
            break;
        }
    }
    if (aid_len == 0) goto done;

    /* ---- Step 3: SELECT AID -------------------------------------- */
    uint8_t sel_cmd[32];
    uint8_t sel_len = 0;
    sel_cmd[sel_len++] = 0x00;
    sel_cmd[sel_len++] = 0xA4;
    sel_cmd[sel_len++] = 0x04;
    sel_cmd[sel_len++] = 0x00;
    sel_cmd[sel_len++] = aid_len;
    memcpy(&sel_cmd[sel_len], aid, aid_len);
    sel_len += aid_len;
    sel_cmd[sel_len++] = 0x00;

    uint8_t *sel_resp;
    uint16_t sel_rlen;
    if (!SEND_APDU(sel_cmd, sel_len, &sel_resp, &sel_rlen)) goto done;
    APPEND_PAIR(sel_cmd, sel_len, sel_resp, sel_rlen);
    num_apdus++;

    /* ---- Step 4: GPO - parse PDOL from SELECT AID FCI, fill zeros ------- */
    /* PDOL is tag 9F38 in the FCI (sel_resp). Parse it to know how many
     * bytes the card expects. Fill all fields with zeros (offline scan). */
    uint8_t pdol_len = 0;
    for (uint8_t pi = 0; pi + 2 < sel_rlen; pi++) {
        /* 2-byte tag detection: first byte has bits[4:0] == 0x1F */
        uint8_t ptag1 = sel_resp[pi];
        uint8_t ptag2 = (((ptag1 & 0x1F) == 0x1F) && pi + 1 < sel_rlen) ? sel_resp[pi + 1] : 0;
        uint16_t ftag = ((ptag1 & 0x1F) == 0x1F) ? (((uint16_t)ptag1 << 8) | ptag2) : ptag1;
        uint8_t flen_off = (((ptag1 & 0x1F) == 0x1F)) ? 2 : 1;
        if (pi + flen_off >= sel_rlen) break;
        uint8_t flen = sel_resp[pi + flen_off];
        if (ftag == 0x9F38) {
            /* Sum DOL field lengths to get total PDOL data size */
            uint8_t di = pi + flen_off + 1;
            uint8_t dend = di + flen;
            while (di < dend && di + 1 < sel_rlen) {
                uint8_t dol_tl = ((sel_resp[di] & 0x1F) == 0x1F) ? 2 : 1;
                if (di + dol_tl >= sel_rlen) break;
                pdol_len += sel_resp[di + dol_tl];
                di += dol_tl + 1;
            }
            break;
        }
        if (flen_off + flen < 255) pi += flen_off + flen - 1;
        else break;
    }
    /* ---- Step 5: GPO -----------------------------------------------
     * Build GPO from parsed PDOL. pdol_len from FCI may be 0 if truncated.
     * BUILD_GPO fills the PDOL data: TTQ = A0 00 00 00 for first 4 bytes
     * (MSD+EMV contactless, offline, no DDA), rest zeros.
     * TTQ=A0000000 is the lowest-security POS profile; Mastercard and Visa
     * contactless cards respond to it even without a full terminal setup. */
    static uint8_t gpo_buf[8 + 44]; /* static: keep off stack */
    /* PDOL template: TTQ first 4 bytes, zeros after.
     * TTQ A0000000: MSD+EMV contactless capable, offline, no CDA/DDA. */
    static const uint8_t gpo_pdol_template[44] = {
        0xA0, 0x00, 0x00, 0x00,  /* TTQ (9F66): MSD+cEMV, offline, no DDA */
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00,  /* Amount Authorised (9F02) */
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00,  /* Amount Other (9F03) */
        0x02, 0x08,                           /* Country Code (9F1A): Norway */
        0x00, 0x00, 0x00, 0x00, 0x00,         /* TVR (95) */
        0x09, 0x78,                           /* Currency (5F2A): EUR */
        0x25, 0x01, 0x01,                     /* Date (9A) */
        0x00,                                 /* Transaction Type (9C) */
        0x00, 0x00, 0x00, 0x00,               /* Unpredictable Number (9F37) */
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,  /* extra zeros */
        0x00, 0x00, 0x00
    };
    uint8_t gpo_len = 0;
    uint8_t *gpo_resp = NULL;
    uint16_t gpo_rlen = 0;
    if (pdol_len > 44) pdol_len = 0;
#define BUILD_GPO(pl) do { \
        gpo_len = 0; \
        gpo_buf[gpo_len++]=0x80; gpo_buf[gpo_len++]=0xA8; \
        gpo_buf[gpo_len++]=0x00; gpo_buf[gpo_len++]=0x00; \
        gpo_buf[gpo_len++]=(uint8_t)((pl)+2); \
        gpo_buf[gpo_len++]=0x83; gpo_buf[gpo_len++]=(pl); \
        memcpy(&gpo_buf[gpo_len], gpo_pdol_template, \
               (pl) <= sizeof(gpo_pdol_template) ? (pl) : sizeof(gpo_pdol_template)); \
        if ((pl) > sizeof(gpo_pdol_template)) \
            memset(&gpo_buf[gpo_len + sizeof(gpo_pdol_template)], 0, \
                   (pl) - sizeof(gpo_pdol_template)); \
        gpo_len += (pl); \
        gpo_buf[gpo_len++]=0x00; \
    } while(0)
#define GPO_OK(rp,rl) ((rl)>=2 && \
        ((rp)[0]==0x77||(rp)[0]==0x80|| \
         ((rp)[(rl)-2]==0x90&&(rp)[(rl)-1]==0x00)))
    /* Attempt 1: use PDOL length from FCI (may be 0 if truncated) */
    BUILD_GPO(pdol_len);
    if (!SEND_APDU(gpo_buf, gpo_len, &gpo_resp, &gpo_rlen) ||
            !GPO_OK(gpo_resp, gpo_rlen)) {
        /* Attempt 2: try 4 bytes (TTQ only - some Visa/MC accept this) */
        if (pdol_len != 4) {
            BUILD_GPO(4);
            if (SEND_APDU(gpo_buf, gpo_len, &gpo_resp, &gpo_rlen) &&
                    GPO_OK(gpo_resp, gpo_rlen)) goto gpo_done;
        }
        /* Attempt 3: try 29 bytes (common Mastercard/Visa PDOL size) */
        if (pdol_len != 29) {
            BUILD_GPO(29);
            if (SEND_APDU(gpo_buf, gpo_len, &gpo_resp, &gpo_rlen) &&
                    GPO_OK(gpo_resp, gpo_rlen)) goto gpo_done;
        }
        /* Attempt 4: try 33 bytes (MC with Amount+Country+Currency fields) */
        if (pdol_len != 33) {
            BUILD_GPO(33);
            if (SEND_APDU(gpo_buf, gpo_len, &gpo_resp, &gpo_rlen) &&
                    GPO_OK(gpo_resp, gpo_rlen)) goto gpo_done;
        }
        /* Attempts 5-7: additional MC sizes (+TermType, +DataAuth, +IssuerAppData) */
        {
            static const uint8_t extra_pl[] = {34, 36, 38};
            for (uint8_t ei = 0; ei < sizeof(extra_pl); ei++) {
                uint8_t pl = extra_pl[ei];
                if (pl == pdol_len || pl == 4 || pl == 29 || pl == 33) continue;
                BUILD_GPO(pl);
                if (SEND_APDU(gpo_buf, gpo_len, &gpo_resp, &gpo_rlen) &&
                        GPO_OK(gpo_resp, gpo_rlen)) goto gpo_done;
            }
        }
        goto done;  /* all attempts failed */
    }
gpo_done:
#undef BUILD_GPO
#undef GPO_OK
    APPEND_PAIR(gpo_buf, gpo_len, gpo_resp, gpo_rlen);
    num_apdus++;
    uint8_t *afl = NULL;
    uint8_t afl_len = 0;
    if (gpo_rlen > 0 && gpo_resp[0] == 0x77) {
        /* Format 2: find tag 94 */
        for (uint8_t i = 2; i + 1 < gpo_rlen;) {
            uint8_t t = gpo_resp[i];
            uint8_t l = gpo_resp[i + 1];
            if (t == 0x94) { afl = &gpo_resp[i + 2]; afl_len = l; break; }
            i += 2 + l;
        }
    } else if (gpo_rlen > 3 && gpo_resp[0] == 0x80) {
        afl = &gpo_resp[3];
        afl_len = gpo_rlen - 3 - 2;
    }
    if (afl == NULL || afl_len == 0) goto done;

    /* Copy AFL to local buffer before READ RECORDs.
     * afl points into chain_buf which is overwritten by each SEND_APDU call.
     * Without this copy, the 2nd+ AFL entries become garbage after the first
     * READ RECORD, causing last=0xFF and up to 255 timeout loops per entry. */
    static uint8_t afl_buf[32];  /* max 8 AFL entries × 4 bytes */
    if (afl_len > sizeof(afl_buf)) afl_len = (uint8_t)sizeof(afl_buf);
    memcpy(afl_buf, afl, afl_len);
    afl = afl_buf;

    /* READ each record */
    for (uint8_t a = 0; a + 3 < afl_len; a += 4) {
        uint8_t sfi    = (afl[a] >> 3) & 0x1F;
        uint8_t rec_s  = afl[a + 1];
        uint8_t rec_e  = afl[a + 2];
        if (sfi == 0 || rec_s > rec_e) continue;
        for (uint8_t r = rec_s; r <= rec_e; r++) {
            uint8_t rr_cmd[5] = {0x00, 0xB2, r, (uint8_t)((sfi << 3) | 4), 0x00};
            uint8_t *rr_resp;
            uint16_t rr_rlen;
            if (!SEND_APDU(rr_cmd, 5, &rr_resp, &rr_rlen)) {
                /* RC522 FIFO is 64 bytes - records > 61 bytes fail.
                 * Skip silently rather than aborting the whole scan. */
                NRF_LOG_INFO("14A4_EMV_SCAN: READ RECORD SFI=%d rec=%d failed (response too large?)", sfi, r);
                continue;
            }
            APPEND_PAIR(rr_cmd, 5, rr_resp, rr_rlen);
            num_apdus++;
        }
    }

done:
    pcd_14a_reader_timeout_set(DEF_COM_TIMEOUT);
    out[num_apdus_offset] = num_apdus;
    /* Return HF_TAG_OK even with 0 APDUs so Python can see tag info */
    return data_frame_make(cmd, STATUS_HF_TAG_OK, out_len, out);
}

static data_frame_tx_t *cmd_processor_hf14a_4_debug_counters(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    uint8_t buf[4];
    nfc_tag_14a_4_get_debug_counters(&buf[0], &buf[1], &buf[2], &buf[3]);
    return data_frame_make(cmd, STATUS_SUCCESS, 4, buf);
}
#endif
static cmd_data_map_t m_data_cmd_map[] = {
    {    DATA_CMD_GET_APP_VERSION,              NULL,                        cmd_processor_get_app_version,               NULL                   },
    {    DATA_CMD_CHANGE_DEVICE_MODE,           NULL,                        cmd_processor_change_device_mode,            NULL                   },
    {    DATA_CMD_GET_DEVICE_MODE,              NULL,                        cmd_processor_get_device_mode,               NULL                   },
    {    DATA_CMD_SET_ACTIVE_SLOT,              NULL,                        cmd_processor_set_active_slot,               NULL                   },
    {    DATA_CMD_SET_SLOT_TAG_TYPE,            NULL,                        cmd_processor_set_slot_tag_type,             NULL                   },
    {    DATA_CMD_SET_SLOT_DATA_DEFAULT,        NULL,                        cmd_processor_set_slot_data_default,         NULL                   },
    {    DATA_CMD_SET_SLOT_ENABLE,              NULL,                        cmd_processor_set_slot_enable,               NULL                   },
    {    DATA_CMD_SET_SLOT_TAG_NICK,            NULL,                        cmd_processor_set_slot_tag_nick,             NULL                   },
    {    DATA_CMD_GET_SLOT_TAG_NICK,            NULL,                        cmd_processor_get_slot_tag_nick,             NULL                   },
    {    DATA_CMD_SLOT_DATA_CONFIG_SAVE,        NULL,                        cmd_processor_slot_data_config_save,         NULL                   },
    {    DATA_CMD_ENTER_BOOTLOADER,             NULL,                        cmd_processor_enter_bootloader,              NULL                   },
    {    DATA_CMD_GET_DEVICE_CHIP_ID,           NULL,                        cmd_processor_get_device_chip_id,            NULL                   },
    {    DATA_CMD_GET_DEVICE_ADDRESS,           NULL,                        cmd_processor_get_device_address,            NULL                   },
    {    DATA_CMD_SAVE_SETTINGS,                NULL,                        cmd_processor_save_settings,                 NULL                   },
    {    DATA_CMD_RESET_SETTINGS,               NULL,                        cmd_processor_reset_settings,                NULL                   },
    {    DATA_CMD_SET_ANIMATION_MODE,           NULL,                        cmd_processor_set_animation_mode,            NULL                   },
    {    DATA_CMD_GET_ANIMATION_MODE,           NULL,                        cmd_processor_get_animation_mode,            NULL                   },
    {    DATA_CMD_GET_GIT_VERSION,              NULL,                        cmd_processor_get_git_version,               NULL                   },
    {    DATA_CMD_GET_ACTIVE_SLOT,              NULL,                        cmd_processor_get_active_slot,               NULL                   },
    {    DATA_CMD_GET_SLOT_INFO,                NULL,                        cmd_processor_get_slot_info,                 NULL                   },
    {    DATA_CMD_WIPE_FDS,                     NULL,                        cmd_processor_wipe_fds,                      NULL                   },
    {    DATA_CMD_DELETE_SLOT_TAG_NICK,         NULL,                        cmd_processor_delete_slot_tag_nick,          NULL                   },
    {    DATA_CMD_GET_ENABLED_SLOTS,            NULL,                        cmd_processor_get_enabled_slots,             NULL                   },
    {    DATA_CMD_DELETE_SLOT_SENSE_TYPE,       NULL,                        cmd_processor_delete_slot_sense_type,        NULL                   },
    {    DATA_CMD_DEVICE_STATE,                 NULL,                        cmd_processor_device_state,                 NULL                   },
    {    DATA_CMD_GET_STORAGE_STATS,            NULL,                        cmd_processor_get_storage_stats,            NULL                   },
    {    DATA_CMD_DISCARD_PROFILE_STAGING,      NULL,                        cmd_processor_discard_profile_staging,      NULL                   },
    {    DATA_CMD_HF_GET_SLOT_PROFILES,          NULL,                        cmd_processor_get_profiles,                 NULL                   },
    {    DATA_CMD_HF_SET_SLOT_PROFILES,          before_profile_write,        cmd_processor_set_profiles,                 after_profile_write    },
    {    DATA_CMD_HF_READ_PROFILE,               NULL,                        cmd_processor_hf_profile_read,              NULL                   },
    {    DATA_CMD_HF_WRITE_PROFILE,              before_profile_stage,        cmd_processor_hf_profile_write,             NULL                   },
    {    DATA_CMD_HF_GET_PROFILE_POS,            NULL,                        cmd_processor_profile_pos,                  NULL                   },
    {    DATA_CMD_HF_GET_PROFILES_SUMMARY,       NULL,                        cmd_processor_profiles_summary,             NULL                   },
    {    DATA_CMD_HF_SELECT_PROFILE,             before_profile_write,        cmd_processor_select_profile,               after_profile_write    },
    {    DATA_CMD_HF_SET_PROFILE_MODE,           before_profile_write,        cmd_processor_set_profile_mode,             after_profile_write    },
    {    DATA_CMD_HF_GET_PROFILE_MODE,           NULL,                        cmd_processor_get_profile_mode,             NULL                   },
    {    DATA_CMD_HF_GET_PROFILE_META,           NULL,                        cmd_processor_get_profile_meta,             NULL                   },
    {    DATA_CMD_HF_SET_PROFILE_META,           before_profile_stage,        cmd_processor_set_profile_meta,             NULL                   },
    {    DATA_CMD_LF_GET_SLOT_PROFILES,          NULL,                        cmd_processor_get_profiles,                 NULL                   },
    {    DATA_CMD_LF_SET_SLOT_PROFILES,          before_profile_write,        cmd_processor_set_profiles,                 after_profile_write    },
    {    DATA_CMD_LF_GET_PROFILE_POS,            NULL,                        cmd_processor_profile_pos,                  NULL                   },
    {    DATA_CMD_LF_SELECT_PROFILE,             before_profile_write,        cmd_processor_select_profile,               after_profile_write    },
    {    DATA_CMD_LF_SET_PROFILE_MODE,           before_profile_write,        cmd_processor_set_profile_mode,             after_profile_write    },
    {    DATA_CMD_LF_GET_PROFILE_MODE,           NULL,                        cmd_processor_get_profile_mode,             NULL                   },
    {    DATA_CMD_LF_GET_PROFILE_META,           NULL,                        cmd_processor_get_profile_meta,             NULL                   },
    {    DATA_CMD_LF_SET_PROFILE_META,           before_profile_stage,        cmd_processor_set_profile_meta,             NULL                   },
    {    DATA_CMD_GET_BATTERY_INFO,             NULL,                        cmd_processor_get_battery_info,              NULL                   },
    {    DATA_CMD_GET_BATTERY_INFO_EX,          NULL,                        cmd_processor_get_battery_info_ex,           NULL                   },
    {    DATA_CMD_GET_BUTTON_PRESS_CONFIG,      NULL,                        cmd_processor_get_button_press_config,       NULL                   },
    {    DATA_CMD_SET_BUTTON_PRESS_CONFIG,      NULL,                        cmd_processor_set_button_press_config,       NULL                   },
    {    DATA_CMD_GET_LONG_BUTTON_PRESS_CONFIG, NULL,                        cmd_processor_get_long_button_press_config,  NULL                   },
    {    DATA_CMD_SET_LONG_BUTTON_PRESS_CONFIG, NULL,                        cmd_processor_set_long_button_press_config,  NULL                   },
    {    DATA_CMD_GET_BLE_PAIRING_KEY,          NULL,                        cmd_processor_get_ble_connect_key,           NULL                   },
    {    DATA_CMD_SET_BLE_PAIRING_KEY,          NULL,                        cmd_processor_set_ble_connect_key,           NULL                   },
    {    DATA_CMD_DELETE_ALL_BLE_BONDS,         NULL,                        cmd_processor_delete_all_ble_bonds,          NULL                   },
    {    DATA_CMD_GET_DEVICE_MODEL,             NULL,                        cmd_processor_get_device_model,              NULL                   },
    {    DATA_CMD_GET_DEVICE_SETTINGS,          NULL,                        cmd_processor_get_device_settings,           NULL                   },
    {    DATA_CMD_GET_DEVICE_CAPABILITIES,      NULL,                        cmd_processor_get_device_capabilities,       NULL                   },
    {    DATA_CMD_GET_BLE_PAIRING_ENABLE,       NULL,                        cmd_processor_get_ble_pairing_enable,        NULL                   },
    {    DATA_CMD_SET_BLE_PAIRING_ENABLE,       NULL,                        cmd_processor_set_ble_pairing_enable,        NULL                   },
    {    DATA_CMD_GET_SLEEP_TIMEOUT,            NULL,                        cmd_processor_get_sleep_timeout,             NULL                   },
    {    DATA_CMD_SET_SLEEP_TIMEOUT,            NULL,                        cmd_processor_set_sleep_timeout,             NULL                   },
    {    DATA_CMD_GET_ALL_SLOT_NICKS,           NULL,                        cmd_processor_get_all_slot_nicks,            NULL                   },
    {    DATA_CMD_SET_SLOT_COLOR,               NULL,                        cmd_processor_set_slot_color,                NULL                   },
    {    DATA_CMD_GET_ALL_SLOT_COLORS,          NULL,                        cmd_processor_get_all_slot_colors,           NULL                   },
    {    DATA_CMD_SET_SLOT_COLOR_MODE,          NULL,                        cmd_processor_set_slot_color_mode,           NULL                   },
    {    DATA_CMD_GET_ALL_SLOT_COLOR_MODES,     NULL,                        cmd_processor_get_all_slot_color_modes,      NULL                   },
    {    DATA_CMD_GET_LONG_PRESS_THRESHOLD,     NULL,                        cmd_processor_get_long_press_threshold,      NULL                   },
    {    DATA_CMD_SET_LONG_PRESS_THRESHOLD,     NULL,                        cmd_processor_set_long_press_threshold,      NULL                   },
    {    DATA_CMD_GET_BUTTON_WAKE_LOCK,         NULL,                        cmd_processor_get_button_wake_lock,          NULL                   },
    {    DATA_CMD_SET_BUTTON_WAKE_LOCK,         NULL,                        cmd_processor_set_button_wake_lock,          NULL                   },
    {    DATA_CMD_GET_LED_BRIGHTNESS,           NULL,                        cmd_processor_get_led_brightness,            NULL                   },
    {    DATA_CMD_SET_LED_BRIGHTNESS,           NULL,                        cmd_processor_set_led_brightness,            NULL                   },

#if defined(PROJECT_CHAMELEON_ULTRA)

    {    DATA_CMD_HF14A_SCAN,                   before_hf_reader_run,        cmd_processor_hf14a_scan,                    after_hf_reader_run    },
    {    DATA_CMD_MF1_DETECT_SUPPORT,           before_hf_reader_run,        cmd_processor_mf1_detect_support,            after_hf_reader_run    },
    {    DATA_CMD_MF1_DETECT_PRNG,              before_hf_reader_run,        cmd_processor_mf1_detect_prng,               after_hf_reader_run    },
    {    DATA_CMD_MF1_STATIC_NESTED_ACQUIRE,    before_hf_reader_run,        cmd_processor_mf1_static_nested_acquire,     after_hf_reader_run    },
    {    DATA_CMD_MF1_DARKSIDE_ACQUIRE,         before_hf_reader_run,        cmd_processor_mf1_darkside_acquire,          after_hf_reader_run    },
    {    DATA_CMD_MF1_DETECT_NT_DIST,           before_hf_reader_run,        cmd_processor_mf1_detect_nt_dist,            after_hf_reader_run    },
    {    DATA_CMD_MF1_NESTED_ACQUIRE,           before_hf_reader_run,        cmd_processor_mf1_nested_acquire,            after_hf_reader_run    },
    {    DATA_CMD_MF1_ENC_NESTED_ACQUIRE,       before_hf_reader_run,        cmd_processor_mf1_enc_nested_acquire,        after_hf_reader_run    },
    {    DATA_CMD_MF1_ENC_NESTED_WITH_KEY,      before_hf_reader_run,        cmd_processor_mf1_enc_nested_with_key,       after_hf_reader_run    },

    {    DATA_CMD_MF1_AUTH_ONE_KEY_BLOCK,       before_hf_reader_run,        cmd_processor_mf1_auth_one_key_block,        after_hf_reader_run    },
    {    DATA_CMD_MF1_READ_ONE_BLOCK,           before_hf_reader_run,        cmd_processor_mf1_read_one_block,            after_hf_reader_run    },
    {    DATA_CMD_MF1_WRITE_ONE_BLOCK,          before_hf_reader_run,        cmd_processor_mf1_write_one_block,           after_hf_reader_run    },
    {    DATA_CMD_MF0_ULC_AUTH,                 before_hf_reader_run,        cmd_processor_mf0_ulc_auth,                  after_hf_reader_run    },
    {    DATA_CMD_MF0_ULC_READ,                 before_hf_reader_run,        cmd_processor_mf0_ulc_read,                  after_hf_reader_run    },
    {    DATA_CMD_MF0_ULC_WRITE,                before_hf_reader_run,        cmd_processor_mf0_ulc_write,                 after_hf_reader_run    },
    {    DATA_CMD_MF0_ULC_SET_KEY,              before_hf_reader_run,        cmd_processor_mf0_ulc_set_key,               after_hf_reader_run    },
    {    DATA_CMD_HF14A_RAW,                    before_reader_run,           cmd_processor_hf14a_raw,                     NULL                   },
    {    DATA_CMD_MF1_MANIPULATE_VALUE_BLOCK,   before_hf_reader_run,        cmd_processor_mf1_manipulate_value_block,    after_hf_reader_run    },
    {    DATA_CMD_MF1_CHECK_KEYS_OF_SECTORS,    before_hf_reader_run,        cmd_processor_mf1_check_keys_of_sectors,     after_hf_reader_run    },
    {    DATA_CMD_MF1_HARDNESTED_ACQUIRE,       before_hf_reader_run,        cmd_processor_mf1_hardnested_nonces_acquire, after_hf_reader_run    },
    {    DATA_CMD_MF1_CHECK_KEYS_ON_BLOCK,      before_hf_reader_run,        cmd_processor_mf1_check_keys_on_block,       after_hf_reader_run    },

    {    DATA_CMD_EM410X_SCAN,                  before_reader_run,           cmd_processor_em410x_scan,                   NULL                   },
    {    DATA_CMD_LF_EDGE_CAPTURE,              before_reader_run,           cmd_processor_lf_edge_capture,               NULL                   },
    {    DATA_CMD_EM410X_WRITE_TO_T55XX,        before_reader_run,           cmd_processor_em410x_write_to_t55xx,         NULL                   },
    {    DATA_CMD_EM410X_ELECTRA_WRITE_TO_T55XX, before_reader_run,           cmd_processor_em410x_electra_write_to_t55xx, NULL                   },
    {    DATA_CMD_HIDPROX_SCAN,                 before_reader_run,           cmd_processor_hidprox_scan,                  NULL                   },
    {    DATA_CMD_HIDPROX_WRITE_TO_T55XX,       before_reader_run,           cmd_processor_hidprox_write_to_t55xx,        NULL                   },
    {    DATA_CMD_VIKING_SCAN,                  before_reader_run,           cmd_processor_viking_scan,                   NULL                   },
    {    DATA_CMD_VIKING_WRITE_TO_T55XX,        before_reader_run,           cmd_processor_viking_write_to_t55xx,         NULL                   },
    {    DATA_CMD_IOPROX_SCAN,                  before_reader_run,           cmd_processor_ioprox_scan,                   NULL                   },
    {    DATA_CMD_IOPROX_WRITE_TO_T55XX,        before_reader_run,           cmd_processor_ioprox_write_to_t55xx,         NULL                   },
    {    DATA_CMD_PAC_SCAN,                     before_reader_run,           cmd_processor_pac_scan,                      NULL                   },
    {    DATA_CMD_PAC_WRITE_TO_T55XX,           before_reader_run,           cmd_processor_pac_write_to_t55xx,            NULL                   },
    {    DATA_CMD_JABLOTRON_SCAN,               before_reader_run,           cmd_processor_jablotron_scan,                NULL                   },
    {    DATA_CMD_JABLOTRON_WRITE_TO_T55XX,     before_reader_run,           cmd_processor_jablotron_write_to_t55xx,      NULL                   },
    {    DATA_CMD_PYRAMID_SCAN,                 before_reader_run,           cmd_processor_pyramid_scan,                  NULL                   },
    {    DATA_CMD_IDTECK_SCAN,                  before_reader_run,           cmd_processor_idteck_scan,                   NULL                   },
    {    DATA_CMD_INDALA,                       before_reader_run,           cmd_processor_indala,                        NULL                   },
    {    DATA_CMD_LF_AUTO_SCAN,                 before_reader_run,           cmd_processor_lf_auto_scan,                  NULL                   },
    {    DATA_CMD_IDTECK_WRITE_TO_T55XX,        before_reader_run,           cmd_processor_idteck_write_to_t55xx,         NULL                   },
    {    DATA_CMD_LF_T55XX_WRITE,               before_reader_run,           cmd_processor_lf_t55xx_write,                NULL                   },
    {    DATA_CMD_ADC_GENERIC_READ,             before_reader_run,           cmd_processor_generic_read,                  NULL                   },

    {    DATA_CMD_HF14A_SET_FIELD_ON,           before_reader_run,           cmd_processor_hf14a_set_field_on,            NULL                   },
    {    DATA_CMD_HF14A_SET_FIELD_OFF,          before_reader_run,           cmd_processor_hf14a_set_field_off,           NULL                   },

    {    DATA_CMD_HF14A_GET_CONFIG,             NULL,                        cmd_processor_hf14a_get_config,              NULL                   },
    {    DATA_CMD_HF14A_SET_CONFIG,             NULL,                        cmd_processor_hf14a_set_config,              NULL                   },

    {    DATA_CMD_IOPROX_DECODE_RAW,            NULL,                        cmd_processor_ioprox_decode_raw,             NULL                   },
    {    DATA_CMD_IOPROX_COMPOSE_ID,            NULL,                        cmd_processor_ioprox_compose_id,             NULL                   },
    {    DATA_CMD_EM4X05_SCAN,                  before_reader_run,           cmd_processor_em4x05_scan,                   NULL                   },
    {    DATA_CMD_EM410X_WRITE_TO_EM4X05,       before_reader_run,           cmd_processor_em410x_write_to_em4x05,        NULL                   },
    {    DATA_CMD_EM4X05_WRITE_WORD,            before_reader_run,           cmd_processor_em4x05_write_word,             NULL                   },
    {    DATA_CMD_EM4X05_READ_WORD,             before_reader_run,           cmd_processor_em4x05_read_word,              NULL                   },
    {    DATA_CMD_LF_SNIFF,                     before_reader_run,           cmd_processor_lf_sniff,                      NULL                   },
    {    DATA_CMD_LF_SNIFF_CHUNK,               NULL,                        cmd_processor_lf_sniff_chunk,                NULL                   },
    {    DATA_CMD_PCF7931_READ,                 before_reader_run,           cmd_processor_pcf7931_read,                  NULL                   },
    {    DATA_CMD_PCF7931_WRITE,                before_reader_run,           cmd_processor_pcf7931_write,                 NULL                   },
    {    DATA_CMD_HF14A_SNIFF,                  NULL,                        cmd_processor_hf14a_sniff,                   NULL                   },
    {    DATA_CMD_HF14A_AUTH_TRACE,             before_hf_reader_run,        cmd_processor_hf14a_auth_trace,              after_hf_reader_run    },

#endif

    {    DATA_CMD_HF14A_GET_ANTI_COLL_DATA,     NULL,                        cmd_processor_hf14a_get_anti_coll_data,      NULL                   },
    {    DATA_CMD_HF14A_SET_ANTI_COLL_DATA,     NULL,                        cmd_processor_hf14a_set_anti_coll_data,      NULL                   },

    {    DATA_CMD_MF1_WRITE_EMU_BLOCK_DATA,     NULL,                        cmd_processor_mf1_write_emu_block_data,      NULL                   },
    {    DATA_CMD_MF1_SET_DETECTION_ENABLE,     NULL,                        cmd_processor_mf1_set_detection_enable,      NULL                   },
    {    DATA_CMD_MF1_GET_DETECTION_COUNT,      NULL,                        cmd_processor_mf1_get_detection_count,       NULL                   },
    {    DATA_CMD_MF1_GET_DETECTION_LOG,        NULL,                        cmd_processor_mf1_get_detection_log,         NULL                   },
    {    DATA_CMD_MF1_GET_DETECTION_ENABLE,     NULL,                        cmd_processor_mf1_get_detection_enable,      NULL                   },
    {    DATA_CMD_MF1_READ_EMU_BLOCK_DATA,      NULL,                        cmd_processor_mf1_read_emu_block_data,       NULL                   },
    {    DATA_CMD_MF1_GET_EMULATOR_CONFIG,      NULL,                        cmd_processor_mf1_get_emulator_config,       NULL                   },
    {    DATA_CMD_MF1_GET_PRNG_TYPE,            NULL,                        cmd_processor_mf1_get_prng_type,             NULL                   },
    {    DATA_CMD_MF1_SET_PRNG_TYPE,            NULL,                        cmd_processor_mf1_set_prng_type,             NULL                   },
    {    DATA_CMD_MF1_GET_GEN1A_MODE,           NULL,                        cmd_processor_mf1_get_gen1a_mode,            NULL                   },
    {    DATA_CMD_MF1_SET_GEN1A_MODE,           NULL,                        cmd_processor_mf1_set_gen1a_mode,            NULL                   },
    {    DATA_CMD_MF1_GET_GEN2_MODE,            NULL,                        cmd_processor_mf1_get_gen2_mode,             NULL                   },
    {    DATA_CMD_MF1_SET_GEN2_MODE,            NULL,                        cmd_processor_mf1_set_gen2_mode,             NULL                   },
    {    DATA_CMD_MF1_GET_BLOCK_ANTI_COLL_MODE, NULL,                        cmd_processor_mf1_get_block_anti_coll_mode,  NULL                   },
    {    DATA_CMD_MF1_SET_BLOCK_ANTI_COLL_MODE, NULL,                        cmd_processor_mf1_set_block_anti_coll_mode,  NULL                   },
    {    DATA_CMD_MF1_GET_WRITE_MODE,           NULL,                        cmd_processor_mf1_get_write_mode,            NULL                   },
    {    DATA_CMD_MF1_SET_WRITE_MODE,           NULL,                        cmd_processor_mf1_set_write_mode,            NULL                   },
    {    DATA_CMD_MF1_GET_FIELD_OFF_DO_RESET,   NULL,                        cmd_processor_mf1_get_field_off_do_reset,    NULL                   },
    {    DATA_CMD_MF1_SET_FIELD_OFF_DO_RESET,   NULL,                        cmd_processor_mf1_set_field_off_do_reset,    NULL                   },

    {    DATA_CMD_MF0_NTAG_GET_UID_MAGIC_MODE,    NULL,                      cmd_processor_mf0_ntag_get_uid_mode,         NULL                   },
    {    DATA_CMD_MF0_NTAG_SET_UID_MAGIC_MODE,    NULL,                      cmd_processor_mf0_ntag_set_uid_mode,         NULL                   },
    {    DATA_CMD_MF0_NTAG_READ_EMU_PAGE_DATA,    NULL,                      cmd_processor_mf0_ntag_read_emu_page_data,   NULL                   },
    {    DATA_CMD_MF0_NTAG_WRITE_EMU_PAGE_DATA,   NULL,                      cmd_processor_mf0_ntag_write_emu_page_data,  NULL                   },
    {    DATA_CMD_MF0_NTAG_GET_VERSION_DATA,      NULL,                      cmd_processor_mf0_ntag_get_version_data,     NULL                   },
    {    DATA_CMD_MF0_NTAG_SET_VERSION_DATA,      NULL,                      cmd_processor_mf0_ntag_set_version_data,     NULL                   },
    {    DATA_CMD_MF0_NTAG_GET_SIGNATURE_DATA,    NULL,                      cmd_processor_mf0_ntag_get_signature_data,   NULL                   },
    {    DATA_CMD_MF0_NTAG_SET_SIGNATURE_DATA,    NULL,                      cmd_processor_mf0_ntag_set_signature_data,   NULL                   },
    {    DATA_CMD_MF0_NTAG_GET_COUNTER_DATA,      NULL,                      cmd_processor_mf0_ntag_get_counter_data,     NULL                   },
    {    DATA_CMD_MF0_NTAG_SET_COUNTER_DATA,      NULL,                      cmd_processor_mf0_ntag_set_counter_data,     NULL                   },
    {    DATA_CMD_MF0_NTAG_RESET_AUTH_CNT,        NULL,                      cmd_processor_mf0_ntag_reset_auth_cnt,       NULL                   },
    {    DATA_CMD_MF0_NTAG_GET_PAGE_COUNT,        NULL,                      cmd_processor_mf0_ntag_get_emu_page_count,   NULL                   },
    {    DATA_CMD_MF0_NTAG_GET_WRITE_MODE,        NULL,                      cmd_processor_mf0_ntag_get_write_mode,       NULL                   },
    {    DATA_CMD_MF0_NTAG_SET_WRITE_MODE,        NULL,                      cmd_processor_mf0_ntag_set_write_mode,       NULL                   },
    {    DATA_CMD_MF0_NTAG_SET_DETECTION_ENABLE,  NULL,                      cmd_processor_mf0_ntag_set_detection_enable, NULL                   },
    {    DATA_CMD_MF0_NTAG_GET_DETECTION_COUNT,   NULL,                      cmd_processor_mf0_ntag_get_detection_count,  NULL                   },
    {    DATA_CMD_MF0_NTAG_GET_DETECTION_LOG,     NULL,                      cmd_processor_mf0_ntag_get_detection_log,    NULL                   },
    {    DATA_CMD_MF0_NTAG_GET_DETECTION_ENABLE,  NULL,                      cmd_processor_mf0_ntag_get_detection_enable, NULL                   },
    {    DATA_CMD_MF0_NTAG_GET_EMULATOR_CONFIG,   NULL,                      cmd_processor_mf0_get_emulator_config,       NULL                   },

    {    DATA_CMD_EM410X_SET_EMU_ID,              NULL,                      cmd_processor_em410x_set_emu_id,             NULL                   },
    {    DATA_CMD_EM410X_GET_EMU_ID,              NULL,                      cmd_processor_em410x_get_emu_id,             NULL                   },
    {    DATA_CMD_LF_SET_CYCLE,                   NULL,                      cmd_processor_lf_set_cycle,                  NULL                   },
    {    DATA_CMD_LF_GET_CYCLE,                   NULL,                      cmd_processor_lf_get_cycle,                  NULL                   },
    {    DATA_CMD_LF_GET_ALL_CYCLES,              NULL,                      cmd_processor_lf_get_all_cycles,             NULL                   },
    {    DATA_CMD_LF_SET_CYCLE_MODE,              NULL,                      cmd_processor_lf_set_cycle_mode,             NULL                   },
    {    DATA_CMD_LF_GET_CYCLE_MODE,              NULL,                      cmd_processor_lf_get_cycle_mode,             NULL                   },
    {    DATA_CMD_LF_GET_ALL_CYCLE_MODES,         NULL,                      cmd_processor_lf_get_all_cycle_modes,        NULL                   },
    {    DATA_CMD_HIDPROX_SET_EMU_ID,             NULL,                      cmd_processor_hidprox_set_emu_id,            NULL                   },
    {    DATA_CMD_HIDPROX_GET_EMU_ID,             NULL,                      cmd_processor_hidprox_get_emu_id,            NULL                   },
    {    DATA_CMD_IOPROX_SET_EMU_ID,              NULL,                      cmd_processor_ioprox_set_emu_id,             NULL                   },
    {    DATA_CMD_IOPROX_GET_EMU_ID,              NULL,                      cmd_processor_ioprox_get_emu_id,             NULL                   },
    {    DATA_CMD_VIKING_SET_EMU_ID,              NULL,                      cmd_processor_viking_set_emu_id,             NULL                   },
    {    DATA_CMD_VIKING_GET_EMU_ID,              NULL,                      cmd_processor_viking_get_emu_id,             NULL                   },
    {    DATA_CMD_PAC_SET_EMU_ID,                 NULL,                      cmd_processor_pac_set_emu_id,                NULL                   },
    {    DATA_CMD_PAC_GET_EMU_ID,                 NULL,                      cmd_processor_pac_get_emu_id,                NULL                   },
    {    DATA_CMD_JABLOTRON_SET_EMU_ID,           NULL,                      cmd_processor_jablotron_set_emu_id,          NULL                   },
    {    DATA_CMD_JABLOTRON_GET_EMU_ID,           NULL,                      cmd_processor_jablotron_get_emu_id,          NULL                   },
    {    DATA_CMD_IDTECK_SET_EMU_ID,              NULL,                      cmd_processor_idteck_set_emu_id,             NULL                   },
    {    DATA_CMD_IDTECK_GET_EMU_ID,              NULL,                      cmd_processor_idteck_get_emu_id,             NULL                   },
    {    DATA_CMD_PYRAMID_SET_EMU_ID,             NULL,                      cmd_processor_pyramid_set_emu_id,            NULL                   },
    {    DATA_CMD_PYRAMID_GET_EMU_ID,             NULL,                      cmd_processor_pyramid_get_emu_id,            NULL                   },
    {    DATA_CMD_LF_SET_FREQ,                    NULL,                      cmd_processor_lf_set_freq,                   NULL                   },
    {    DATA_CMD_LF_GET_FREQ,                    NULL,                      cmd_processor_lf_get_freq,                   NULL                   },
    {    DATA_CMD_LF_GET_ALL_FREQS,               NULL,                      cmd_processor_lf_get_all_freqs,              NULL                   },
    {    DATA_CMD_LF_GET_CYCLE_POS,               NULL,                      cmd_processor_lf_get_cycle_pos,              NULL                   },

    {    DATA_CMD_SEOS_READ_EMU_DATA,             NULL,                      cmd_processor_seos_read_emu_data,            NULL                   },
    {    DATA_CMD_SEOS_WRITE_EMU_DATA,            NULL,                      cmd_processor_seos_write_emu_data,           NULL                   },
    {    DATA_CMD_SEOS_WRITE_EMU_KEYS,            NULL,                      cmd_processor_seos_write_emu_keys,           NULL                   },

    // Slot-addressed HF and LF commands (do not switch active slot)
    {    DATA_CMD_HF14A_GET_SLOT_ANTI_COLL,         NULL,                    cmd_processor_hf14a_get_slot_anti_coll,      NULL                   },
    {    DATA_CMD_HF14A_SET_SLOT_ANTI_COLL,         NULL,                    cmd_processor_hf14a_set_slot_anti_coll,      NULL                   },
    {    DATA_CMD_MF1_READ_SLOT_EMU_BLOCK_DATA,     NULL,                    cmd_processor_mf1_read_slot_emu_block_data,  NULL                   },
    {    DATA_CMD_MF1_WRITE_SLOT_EMU_BLOCK_DATA,    NULL,                    cmd_processor_mf1_write_slot_emu_block_data, NULL                   },
    {    DATA_CMD_MF1_GET_SLOT_EMULATOR_CONFIG,     NULL,                    cmd_processor_mf1_get_slot_emulator_config,  NULL                   },
    {    DATA_CMD_MF1_SET_SLOT_EMULATOR_CONFIG,     NULL,                    cmd_processor_mf1_set_slot_emulator_config,  NULL                   },
    {    DATA_CMD_MF0_NTAG_READ_SLOT_EMU_PAGE_DATA, NULL,                    cmd_processor_mf0_ntag_read_slot_emu_page_data,  NULL               },
    {    DATA_CMD_MF0_NTAG_WRITE_SLOT_EMU_PAGE_DATA,NULL,                    cmd_processor_mf0_ntag_write_slot_emu_page_data, NULL               },
    {    DATA_CMD_MF0_NTAG_GET_SLOT_EMULATOR_CONFIG,NULL,                    cmd_processor_mf0_ntag_get_slot_emulator_config, NULL               },
    {    DATA_CMD_MF0_NTAG_SET_SLOT_EMULATOR_CONFIG,NULL,                    cmd_processor_mf0_ntag_set_slot_emulator_config, NULL               },
    {    DATA_CMD_SEOS_READ_SLOT_EMU_DATA,          NULL,                    cmd_processor_seos_read_slot_emu_data,       NULL                   },
    {    DATA_CMD_SEOS_WRITE_SLOT_EMU_DATA,         NULL,                    cmd_processor_seos_write_slot_emu_data,      NULL                   },
    {    DATA_CMD_SEOS_WRITE_SLOT_EMU_KEYS,         NULL,                    cmd_processor_seos_write_slot_emu_keys,      NULL                   },
    {    DATA_CMD_LF_GET_SLOT_EMU_ID,               NULL,                    cmd_processor_lf_get_slot_emu_id,            NULL                   },
    {    DATA_CMD_LF_SET_SLOT_EMU_ID,               NULL,                    cmd_processor_lf_set_slot_emu_id,            NULL                   },
    {    DATA_CMD_LF_SET_SLOT_CYCLE,                NULL,                    cmd_processor_lf_set_slot_cycle,             NULL                   },
    {    DATA_CMD_LF_SET_SLOT_CYCLE_MODE,           NULL,                    cmd_processor_lf_set_slot_cycle_mode,        NULL                   },
    {    DATA_CMD_LF_SET_SLOT_FREQ,                 NULL,                    cmd_processor_lf_set_slot_freq,              NULL                   },

    /* ISO14443-4 T=CL emulation */
#if defined(PROJECT_CHAMELEON_ULTRA)
    /* ISO14443-4 T=CL emulation */
    {    DATA_CMD_HF14A_4_APDU_RECV,              NULL,                        cmd_processor_hf14a_4_apdu_recv,             NULL                   },
    {    DATA_CMD_HF14A_4_APDU_SEND,              NULL,                        cmd_processor_hf14a_4_apdu_send,             NULL                   },
    {    DATA_CMD_HF14A_4_SET_ANTI_COLL,          NULL,                        cmd_processor_hf14a_4_set_anti_coll,         NULL                   },
    {    DATA_CMD_HF14A_4_STATIC_RESP,            NULL,                        cmd_processor_hf14a_4_static_resp,           NULL                   },
    {    DATA_CMD_HF14A_4_SLOT_STATIC_RESP,       NULL,                        cmd_processor_hf14a_4_slot_static_resp,      NULL                   },
    {    DATA_CMD_HF14A_4_READER_APDU,            before_hf_reader_run,        cmd_processor_hf14a_4_reader_apdu,           NULL                   },
    {    DATA_CMD_HF14A_4_EMV_SCAN,               before_hf_reader_run,        cmd_processor_hf14a_4_emv_scan,              NULL                   },
    {    DATA_CMD_HF14A_4_SESSION,                before_reader_run,           cmd_processor_hf14a_4_session,               NULL                   },
    {    6010,                                     NULL,                        cmd_processor_hf14a_4_debug_counters,        NULL                   },
    /* HF14A scan keeping field alive */
    {    DATA_CMD_HF14A_SCAN_KEEP,                before_hf_reader_run,        cmd_processor_hf14a_scan_keep,               NULL                   },
#endif
};
data_frame_tx_t *cmd_processor_get_device_capabilities(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    size_t count = ARRAYLEN(m_data_cmd_map);
    uint16_t commands[count];
    memset(commands, 0, count * sizeof(uint16_t));

    for (size_t i = 0; i < count; i++) {
        commands[i] = U16HTONS(m_data_cmd_map[i].cmd);
    }

    return data_frame_make(cmd, STATUS_SUCCESS, count * sizeof(uint16_t), (uint8_t *)commands);
}

/**
 * @brief Auto select source to response
 *
 * @param resp data
 */
static void auto_response_data(data_frame_tx_t *resp) {
    // TODO Please select the reply source automatically according to the message source,
    //  and do not reply by checking the validity of the link layer by layer
    if (is_usb_working()) {
        usb_cdc_write(resp->buffer, resp->length);
    } else if (is_nus_working()) {
        nus_data_response(resp->buffer, resp->length);
    } else {
        NRF_LOG_ERROR("No connection valid found at response client.");
    }
}


/**@brief Function to process data frame(cmd)
 */
static void device_state_command_changed(uint16_t cmd, uint16_t length, uint8_t *data) {
    switch (cmd) {
        case DATA_CMD_MF1_SET_DETECTION_ENABLE:
        case DATA_CMD_MF1_SET_GEN1A_MODE:
        case DATA_CMD_MF1_SET_GEN2_MODE:
        case DATA_CMD_MF1_SET_BLOCK_ANTI_COLL_MODE:
        case DATA_CMD_MF1_SET_WRITE_MODE:
        case DATA_CMD_MF1_SET_FIELD_OFF_DO_RESET:
        case DATA_CMD_MF1_SET_PRNG_TYPE:
            tag_emulation_capture_active_settings(HF_SLOT_MF1);
            break;
        case DATA_CMD_MF0_NTAG_SET_UID_MAGIC_MODE:
        case DATA_CMD_MF0_NTAG_SET_WRITE_MODE:
        case DATA_CMD_MF0_NTAG_SET_DETECTION_ENABLE:
            tag_emulation_capture_active_settings(HF_SLOT_MF0);
            break;
        default: break;
    }
    switch (cmd) {
        case DATA_CMD_SET_SLOT_TAG_TYPE:
        case DATA_CMD_SET_SLOT_DATA_DEFAULT:
        case DATA_CMD_SET_SLOT_ENABLE:
        case DATA_CMD_SET_SLOT_TAG_NICK:
        case DATA_CMD_DELETE_SLOT_TAG_NICK:
        case DATA_CMD_DELETE_SLOT_SENSE_TYPE:
        case DATA_CMD_SET_SLOT_COLOR:
        case DATA_CMD_SET_SLOT_COLOR_MODE:
        case DATA_CMD_HF14A_SET_SLOT_ANTI_COLL:
        case DATA_CMD_MF1_WRITE_SLOT_EMU_BLOCK_DATA:
        case DATA_CMD_MF1_SET_SLOT_EMULATOR_CONFIG:
        case DATA_CMD_MF0_NTAG_WRITE_SLOT_EMU_PAGE_DATA:
        case DATA_CMD_MF0_NTAG_SET_SLOT_EMULATOR_CONFIG:
        case DATA_CMD_SEOS_WRITE_SLOT_EMU_DATA:
        case DATA_CMD_SEOS_WRITE_SLOT_EMU_KEYS:
        case DATA_CMD_HF14A_4_SLOT_STATIC_RESP:
        case DATA_CMD_LF_SET_SLOT_EMU_ID:
        case DATA_CMD_LF_SET_SLOT_CYCLE:
        case DATA_CMD_LF_SET_SLOT_CYCLE_MODE:
        case DATA_CMD_LF_SET_SLOT_FREQ:
        case DATA_CMD_HF_SET_PROFILE_MODE:
        case DATA_CMD_LF_SET_PROFILE_MODE:
        case DATA_CMD_HF_SET_PROFILE_META:
        case DATA_CMD_LF_SET_PROFILE_META:
            if (length > 0) device_state_slot_changed(data[0]);
            break;
        case DATA_CMD_MF1_WRITE_EMU_BLOCK_DATA:
        case DATA_CMD_HF14A_SET_ANTI_COLL_DATA:
        case DATA_CMD_MF1_SET_DETECTION_ENABLE:
        case DATA_CMD_MF1_SET_GEN1A_MODE:
        case DATA_CMD_MF1_SET_GEN2_MODE:
        case DATA_CMD_MF1_SET_BLOCK_ANTI_COLL_MODE:
        case DATA_CMD_MF1_SET_WRITE_MODE:
        case DATA_CMD_MF0_NTAG_SET_UID_MAGIC_MODE:
        case DATA_CMD_MF0_NTAG_WRITE_EMU_PAGE_DATA:
        case DATA_CMD_MF0_NTAG_SET_VERSION_DATA:
        case DATA_CMD_MF0_NTAG_SET_SIGNATURE_DATA:
        case DATA_CMD_MF0_NTAG_SET_COUNTER_DATA:
        case DATA_CMD_MF0_NTAG_RESET_AUTH_CNT:
        case DATA_CMD_MF0_NTAG_SET_WRITE_MODE:
        case DATA_CMD_MF0_NTAG_SET_DETECTION_ENABLE:
        case DATA_CMD_MF1_SET_FIELD_OFF_DO_RESET:
        case DATA_CMD_MF1_SET_PRNG_TYPE:
        case DATA_CMD_SEOS_WRITE_EMU_DATA:
        case DATA_CMD_SEOS_WRITE_EMU_KEYS:
        case DATA_CMD_HF14A_4_SET_ANTI_COLL:
        case DATA_CMD_HF14A_4_STATIC_RESP:
        case DATA_CMD_EM410X_SET_EMU_ID:
        case DATA_CMD_LF_SET_CYCLE:
        case DATA_CMD_LF_SET_CYCLE_MODE:
        case DATA_CMD_LF_SET_FREQ:
        case DATA_CMD_HIDPROX_SET_EMU_ID:
        case DATA_CMD_VIKING_SET_EMU_ID:
        case DATA_CMD_PAC_SET_EMU_ID:
        case DATA_CMD_IOPROX_SET_EMU_ID:
        case DATA_CMD_JABLOTRON_SET_EMU_ID:
        case DATA_CMD_IDTECK_SET_EMU_ID:
        case DATA_CMD_PYRAMID_SET_EMU_ID:
            device_state_active_changed();
            break;
        default:
            break;
    }
}

void on_data_frame_received(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    // Older clients can still read the selected card. List mutation is revision-checked
    // through the new commands, so a legacy cycle writer cannot discard a larger list.
    uint8_t profile_slot = tag_emulation_get_slot();
    tag_sense_type_t profile_sense = TAG_SENSE_NO;
    switch (cmd) {
        case DATA_CMD_EM410X_SET_EMU_ID:
        case DATA_CMD_HIDPROX_SET_EMU_ID:
        case DATA_CMD_VIKING_SET_EMU_ID:
        case DATA_CMD_PAC_SET_EMU_ID:
        case DATA_CMD_IOPROX_SET_EMU_ID:
        case DATA_CMD_JABLOTRON_SET_EMU_ID:
        case DATA_CMD_IDTECK_SET_EMU_ID:
        case DATA_CMD_PYRAMID_SET_EMU_ID:
        case DATA_CMD_LF_SET_CYCLE:
        case DATA_CMD_LF_SET_CYCLE_MODE:
        case DATA_CMD_LF_SET_FREQ:
            profile_sense = TAG_SENSE_LF;
            break;
        case DATA_CMD_LF_SET_SLOT_EMU_ID:
        case DATA_CMD_LF_SET_SLOT_CYCLE:
        case DATA_CMD_LF_SET_SLOT_CYCLE_MODE:
        case DATA_CMD_LF_SET_SLOT_FREQ:
            if (length) profile_slot = data[0];
            profile_sense = TAG_SENSE_LF;
            break;
        case DATA_CMD_SET_SLOT_TAG_TYPE:
        case DATA_CMD_SET_SLOT_DATA_DEFAULT:
            if (length == 3) {
                profile_slot = data[0];
                profile_sense = get_sense_type_from_tag_type(profile_u16(data + 1));
            }
            break;
        default: break;
    }
    profile_list_info_t profile_info;
    if (profile_sense != TAG_SENSE_NO && profile_slot < 8 && profile_list_info(profile_slot, profile_sense, &profile_info)) {
        auto_response_data(data_frame_make(cmd, STATUS_NOT_IMPLEMENTED, 0, NULL));
        return;
    }
    data_frame_tx_t *response = NULL;
    bool is_cmd_support = false;
    for (int i = 0; i < ARRAY_SIZE(m_data_cmd_map); i++) {
        if (m_data_cmd_map[i].cmd == cmd) {
            is_cmd_support = true;
            if (m_data_cmd_map[i].cmd_before != NULL) {
                data_frame_tx_t *before_resp = m_data_cmd_map[i].cmd_before(cmd, status, length, data);
                if (before_resp != NULL) {
                    // some problem found before run cmd.
                    response = before_resp;
                    break;
                }
            }
            if (m_data_cmd_map[i].cmd_processor != NULL) response = m_data_cmd_map[i].cmd_processor(cmd, status, length, data);
            if (m_data_cmd_map[i].cmd_after != NULL) {
                data_frame_tx_t *after_resp = m_data_cmd_map[i].cmd_after(cmd, status, length, data);
                if (after_resp != NULL) {
                    // some problem found after run cmd.
                    response = after_resp;
                    break;
                }
            }
            break;
        }
    }
    if (is_cmd_support) {
        // check and response
        if (response != NULL) {
            if (response->length >= 10 && response->buffer[4] == (STATUS_SUCCESS >> 8) && response->buffer[5] == (STATUS_SUCCESS & 0xff)) {
                device_state_command_changed(cmd, length, data);
            }
            auto_response_data(response);
        }
    } else {
        // response cmd unsupported.
        response = data_frame_make(cmd, STATUS_INVALID_CMD, 0, NULL);
        auto_response_data(response);
        NRF_LOG_INFO("Data frame cmd invalid: %d,", cmd);
    }
}
