#include "tag_emulation.h"

#include "app_timer.h"
#include "app_util_platform.h"
#include "crc_utils.h"
#include "device_state.h"
#include "fds_ids.h"
#include "fds_util.h"
#include "lf_tag_em.h"
#include "nfc_14a.h"
#include "nfc_mf0_ntag.h"
#include "nfc_mf1.h"
#include "nfc_14a_4.h"
#include "nfc_seos.h"
#include "nrf_sdh.h"
#include "rgb_marquee.h"
#include "tag_persistence.h"
#include "hf_compact_storage.h"
#include "hf_compact_record.h"
#include <stddef.h>
#include "profile_store.h"

#define NRF_LOG_MODULE_NAME tag_emu
#include "nrf_log.h"
#include "nrf_log_ctrl.h"
#include "nrf_log_default_backends.h"
NRF_LOG_MODULE_REGISTER();

/*
 * A card slot can simulate up to two cards at the same time, one ID 125kHz EM410X, and one IC 13.56MHz 14A.(May be able to support more in the future)
 * When starting, you should start the startup listener on demand (there is no emulated card when there is no data, but you need to monitor the state on demand)
 * If the retrieved card slot configuration has a specified type of card, then loading the specified type of data should be carried out, and the necessary parameters of initialization should be performed.
 * When the on-field entry is detected, in addition to the relevant LED, you also need to start the emulation card according to whether the current data is loaded.
 * In the emulation card, all operations should be carried out based on the data loaded in RAM. After the analog card is over, the modified data should be preserved to Flash
 *
 * ......
 */

// Is the logo in the analog card?
volatile bool g_is_tag_emulating = false;

static tag_specific_type_t tag_specific_type_old2new_lf_values[][2] = {TAG_SPECIFIC_TYPE_OLD2NEW_LF_VALUES};
static tag_specific_type_t tag_specific_type_old2new_hf_values[][2] = {TAG_SPECIFIC_TYPE_OLD2NEW_HF_VALUES};
static tag_specific_type_t tag_specific_type_lf_values[] = {TAG_SPECIFIC_TYPE_LF_VALUES};
static tag_specific_type_t tag_specific_type_hf_values[] = {TAG_SPECIFIC_TYPE_HF_VALUES};

bool is_tag_specific_type_valid(tag_specific_type_t tag_type) {
    bool valid = false;
    for (uint16_t i = 0; i < ARRAYLEN(tag_specific_type_lf_values); i++) {
        valid |= (tag_type == tag_specific_type_lf_values[i]);
    }
    for (uint16_t i = 0; i < ARRAYLEN(tag_specific_type_hf_values); i++) {
        valid |= (tag_type == tag_specific_type_hf_values[i]);
    }
    return valid;
}
// **********************  Specific parameters start **********************

/**
 * Tag data stored in flash. Total length must be aligned by 4 bytes (whole words).
 */
static uint8_t m_tag_data_buffer_lf[LF_CYCLE_SIZE] ALIGN_U32;  // LF card data buffer
static uint16_t m_tag_data_lf_crc;
static bool m_lf_profile_dirty = false;
static tag_data_buffer_t m_tag_data_lf = {sizeof(m_tag_data_buffer_lf), m_tag_data_buffer_lf, &m_tag_data_lf_crc};

static uint8_t m_tag_data_buffer_hf[4500] ALIGN_U32;  // HF card data buffer
static uint16_t m_tag_data_hf_crc;
static tag_data_buffer_t m_tag_data_hf = {sizeof(m_tag_data_buffer_hf), m_tag_data_buffer_hf, &m_tag_data_hf_crc};

// Scratch buffer holding at most one inactive slot's HF record so chunked slot-addressed
// reads/writes avoid repeated FDS reads/rewrites without disturbing the active slot in RAM.
static uint8_t m_slot_scratch_hf[4500] ALIGN_U32;
static tag_data_buffer_t m_slot_scratch_hf_buf = {sizeof(m_slot_scratch_hf), m_slot_scratch_hf, NULL};
static bool m_slot_cache_hf_valid = false;
static bool m_slot_cache_hf_dirty = false;
static uint8_t m_slot_cache_hf_slot = 0;
static uint16_t m_slot_cache_hf_key = 2;
static tag_specific_type_t m_slot_cache_hf_type = TAG_TYPE_UNDEFINED;

APP_TIMER_DEF(m_hf_cycle_timer);
static bool m_hf_cycle_timer_created = false;

// Minimum field-off pause separating reader sessions in both automatic modes.
// Bridges short RF restarts inside multi-step reader exchanges (e.g. Proxmark3
// `hf mf info` / `hf 14a info`, phone NFC polls) while still switching cleanly
// between distinct physical taps.
#define HF_CYCLE_FIELD_GAP_MS 250u

typedef enum {
    HF_CYCLE_IDLE = 0,
    HF_CYCLE_DWELLING,
    HF_CYCLE_SILENCE,
    HF_CYCLE_TAP_DEBOUNCE,
} hf_cycle_phase_t;

static struct {
    bool active;
    uint8_t slot;
    uint16_t count;
    uint8_t mode;
    uint8_t dwell_steps;
    uint8_t silence_steps;
    uint16_t index;
    uint16_t loaded_key;
    tag_specific_type_t loaded_type;
    volatile bool field_present;
    volatile uint32_t field_lost_ticks;
    volatile bool field_saw_activity;
    volatile hf_cycle_phase_t phase;
    volatile bool loading;
    volatile bool tap_switch_pending;
    volatile uint16_t tap_switch_target;
    volatile bool timer_expired;
} m_hf_cycle;

static bool hf_cycle_is_detection_paused(void);

static void hf_cycle_timer_handler(void *p_context) {
    (void)p_context;
    CRITICAL_REGION_ENTER();
    if (!m_hf_cycle.field_present && m_hf_cycle.active &&
        m_hf_cycle.mode == PROFILE_MODE_PER_FIELD &&
        m_hf_cycle.phase == HF_CYCLE_TAP_DEBOUNCE &&
        !hf_cycle_is_detection_paused()) {
        m_hf_cycle.phase = HF_CYCLE_IDLE;
        m_hf_cycle.field_saw_activity = false;
        m_hf_cycle.tap_switch_target = (uint16_t)((m_hf_cycle.index + 1u) % m_hf_cycle.count);
        m_hf_cycle.tap_switch_pending = true;
        profile_runtime_pos_set(TAG_SENSE_HF, m_hf_cycle.slot, m_hf_cycle.tap_switch_target);
        nfc_tag_14a_set_silent(true);
    } else if (m_hf_cycle.mode == PROFILE_MODE_WHILE_PRESENT && m_hf_cycle.phase != HF_CYCLE_IDLE) {
        m_hf_cycle.timer_expired = true;
    }
    CRITICAL_REGION_EXIT();
}

static void hf_cycle_stop_runtime(void) {
    if (m_hf_cycle_timer_created) {
        app_timer_stop(m_hf_cycle_timer);
    }
    CRITICAL_REGION_ENTER();
    m_hf_cycle.field_present = false;
    m_hf_cycle.field_saw_activity = false;
    m_hf_cycle.phase = HF_CYCLE_IDLE;
    m_hf_cycle.loading = false;
    m_hf_cycle.tap_switch_pending = false;
    m_hf_cycle.tap_switch_target = 0;
    m_hf_cycle.timer_expired = false;
    nfc_tag_14a_set_silent(false);
    CRITICAL_REGION_EXIT();
}

/**
 * Eight card slots, each card slot has its own unique configuration
 */
static tag_slot_config_t slotConfig ALIGN_U32 = {
    // Configure activated card slot, default activation of the 0th card slot (the first card)
    .version = TAG_SLOT_CONFIG_CURRENT_VERSION,
    .active_slot = 0,
    // Configuration card slots
    // See tag_emulation_factory_init for actual tag content
    .slots = {
        { .enabled_hf = true,  .enabled_lf = true,  .tag_hf = TAG_TYPE_MIFARE_1024, .tag_lf = TAG_TYPE_EM410X,    },  // 1
        { .enabled_hf = true,  .enabled_lf = false, .tag_hf = TAG_TYPE_MF0ICU1,     .tag_lf = TAG_TYPE_UNDEFINED, },  // 2
        { .enabled_hf = false, .enabled_lf = true,  .tag_hf = TAG_TYPE_UNDEFINED,   .tag_lf = TAG_TYPE_EM410X,    },  // 3
        { .enabled_hf = false, .enabled_lf = false, .tag_hf = TAG_TYPE_UNDEFINED,   .tag_lf = TAG_TYPE_UNDEFINED, },  // 4
        { .enabled_hf = false, .enabled_lf = false, .tag_hf = TAG_TYPE_UNDEFINED,   .tag_lf = TAG_TYPE_UNDEFINED, },  // 5
        { .enabled_hf = false, .enabled_lf = false, .tag_hf = TAG_TYPE_UNDEFINED,   .tag_lf = TAG_TYPE_UNDEFINED, },  // 6
        { .enabled_hf = false, .enabled_lf = false, .tag_hf = TAG_TYPE_UNDEFINED,   .tag_lf = TAG_TYPE_UNDEFINED, },  // 7
        { .enabled_hf = false, .enabled_lf = false, .tag_hf = TAG_TYPE_UNDEFINED,   .tag_lf = TAG_TYPE_UNDEFINED, },  // 8
    },
};
// The card slot configuration unique CRC, once the slot configuration changes, can be checked by CRC
static uint16_t m_slot_config_crc;

// ********************** Specific parameter ends **********************

/**
 * The data of the tag is loaded to the RAM and the mapping table of the operation of the regulating notification,
 * The mapping structure is:
 * Field -type detailed tag type Loading data The notification of the notification of the notification of the notification of the call recovery data before saving the data of the realization data of the function card data
 */
static tag_base_handler_map_t tag_base_map[] = {
    // LF tag emulation
    {TAG_SENSE_LF, TAG_TYPE_EM410X,      lf_tag_data_loadcb,           lf_tag_data_savecb,           lf_tag_em410x_data_factory,    &m_tag_data_lf},
    {TAG_SENSE_LF, TAG_TYPE_EM410X_ELECTRA, lf_tag_data_loadcb,        lf_tag_data_savecb,           lf_tag_em410x_data_factory,    &m_tag_data_lf},
    {TAG_SENSE_LF, TAG_TYPE_HID_PROX,    lf_tag_data_loadcb,           lf_tag_data_savecb,           lf_tag_hidprox_data_factory,   &m_tag_data_lf},
    {TAG_SENSE_LF, TAG_TYPE_IOPROX,      lf_tag_data_loadcb,           lf_tag_data_savecb,           lf_tag_ioprox_data_factory,    &m_tag_data_lf},
    {TAG_SENSE_LF, TAG_TYPE_VIKING,      lf_tag_data_loadcb,           lf_tag_data_savecb,           lf_tag_viking_data_factory,    &m_tag_data_lf},
    {TAG_SENSE_LF, TAG_TYPE_PAC,         lf_tag_data_loadcb,           lf_tag_data_savecb,           lf_tag_pac_data_factory,       &m_tag_data_lf},
    {TAG_SENSE_LF, TAG_TYPE_JABLOTRON,   lf_tag_data_loadcb,           lf_tag_data_savecb,           lf_tag_jablotron_data_factory, &m_tag_data_lf},
    {TAG_SENSE_LF, TAG_TYPE_IDTECK,      lf_tag_data_loadcb,           lf_tag_data_savecb,           lf_tag_idteck_data_factory,    &m_tag_data_lf},
    {TAG_SENSE_LF, TAG_TYPE_INDALA,      lf_tag_data_loadcb,           lf_tag_data_savecb,           lf_tag_indala_data_factory,    &m_tag_data_lf},
    {TAG_SENSE_LF, TAG_TYPE_FARPOINTE_PYRAMID, lf_tag_data_loadcb,     lf_tag_data_savecb,           lf_tag_pyramid_data_factory,   &m_tag_data_lf},
    {TAG_SENSE_LF, TAG_TYPE_PARADOX,          lf_tag_data_loadcb,     lf_tag_data_savecb,           lf_tag_paradox_data_factory,   &m_tag_data_lf},
    // MF1 tag emulation
    {TAG_SENSE_HF, TAG_TYPE_MIFARE_Mini, nfc_tag_mf1_data_loadcb,      nfc_tag_mf1_data_savecb,      nfc_tag_mf1_data_factory,      &m_tag_data_hf},
    {TAG_SENSE_HF, TAG_TYPE_MIFARE_1024, nfc_tag_mf1_data_loadcb,      nfc_tag_mf1_data_savecb,      nfc_tag_mf1_data_factory,      &m_tag_data_hf},
    {TAG_SENSE_HF, TAG_TYPE_MIFARE_2048, nfc_tag_mf1_data_loadcb,      nfc_tag_mf1_data_savecb,      nfc_tag_mf1_data_factory,      &m_tag_data_hf},
    {TAG_SENSE_HF, TAG_TYPE_MIFARE_4096, nfc_tag_mf1_data_loadcb,      nfc_tag_mf1_data_savecb,      nfc_tag_mf1_data_factory,      &m_tag_data_hf},
    // NTAG tag emulation
    {TAG_SENSE_HF, TAG_TYPE_NTAG_210,    nfc_tag_mf0_ntag_data_loadcb, nfc_tag_mf0_ntag_data_savecb, nfc_tag_mf0_ntag_data_factory, &m_tag_data_hf},
    {TAG_SENSE_HF, TAG_TYPE_NTAG_212,    nfc_tag_mf0_ntag_data_loadcb, nfc_tag_mf0_ntag_data_savecb, nfc_tag_mf0_ntag_data_factory, &m_tag_data_hf},
    {TAG_SENSE_HF, TAG_TYPE_NTAG_213,    nfc_tag_mf0_ntag_data_loadcb, nfc_tag_mf0_ntag_data_savecb, nfc_tag_mf0_ntag_data_factory, &m_tag_data_hf},
    {TAG_SENSE_HF, TAG_TYPE_NTAG_215,    nfc_tag_mf0_ntag_data_loadcb, nfc_tag_mf0_ntag_data_savecb, nfc_tag_mf0_ntag_data_factory, &m_tag_data_hf},
    {TAG_SENSE_HF, TAG_TYPE_NTAG_216,    nfc_tag_mf0_ntag_data_loadcb, nfc_tag_mf0_ntag_data_savecb, nfc_tag_mf0_ntag_data_factory, &m_tag_data_hf},
    // MF0 tag emulation
    {TAG_SENSE_HF, TAG_TYPE_MF0ICU1,     nfc_tag_mf0_ntag_data_loadcb, nfc_tag_mf0_ntag_data_savecb, nfc_tag_mf0_ntag_data_factory, &m_tag_data_hf},
    {TAG_SENSE_HF, TAG_TYPE_MF0ICU2,     nfc_tag_mf0_ntag_data_loadcb, nfc_tag_mf0_ntag_data_savecb, nfc_tag_mf0_ntag_data_factory, &m_tag_data_hf},
    {TAG_SENSE_HF, TAG_TYPE_MF0UL11,     nfc_tag_mf0_ntag_data_loadcb, nfc_tag_mf0_ntag_data_savecb, nfc_tag_mf0_ntag_data_factory, &m_tag_data_hf},
    {TAG_SENSE_HF, TAG_TYPE_MF0UL21,     nfc_tag_mf0_ntag_data_loadcb, nfc_tag_mf0_ntag_data_savecb, nfc_tag_mf0_ntag_data_factory, &m_tag_data_hf},
    // ISO14443-4 T=CL emulation
    {TAG_SENSE_HF, TAG_TYPE_HF14A_4,     nfc_tag_14a_4_data_loadcb,    nfc_tag_14a_4_data_savecb,    nfc_tag_14a_4_data_factory,    &m_tag_data_hf},
    {TAG_SENSE_HF, TAG_TYPE_SEOS,        nfc_tag_seos_data_loadcb,     nfc_tag_seos_data_savecb,     nfc_tag_seos_data_factory,     &m_tag_data_hf},
};

static void tag_emulation_load_config(void);
static ret_code_t tag_emulation_save_config(void);

/**
 * get the data loader for the specific type of tag
 */
static tag_datas_loadcb_t get_data_loadcb_from_tag_type(tag_specific_type_t type) {
    for (int i = 0; i < ARRAY_SIZE(tag_base_map); i++) {
        if (tag_base_map[i].tag_type == type) {
            return tag_base_map[i].data_on_load;
        }
    }
    return NULL;
}

/**
 * accordingToTheSpecifiedDetailedLabelType,ObtainTheOperationFunctionBeforeTheDataPreservationOfTheData
 */
static tag_datas_savecb_t get_data_savecb_from_tag_type(tag_specific_type_t type) {
    for (int i = 0; i < ARRAY_SIZE(tag_base_map); i++) {
        if (tag_base_map[i].tag_type == type) {
            return tag_base_map[i].data_on_save;
        }
    }
    return NULL;
}

/**
 * get factory data for specific tag type
 */
static tag_datas_factory_t get_data_factory_from_tag_type(tag_specific_type_t type) {
    for (int i = 0; i < ARRAY_SIZE(tag_base_map); i++) {
        if (tag_base_map[i].tag_type == type) {
            return tag_base_map[i].data_factory;
        }
    }
    return NULL;
}

/**
 * accordingToTheSpecifiedDetailedLabelType,ObtainItsBasicFieldInductionType
 */
tag_sense_type_t get_sense_type_from_tag_type(tag_specific_type_t type) {
    for (int i = 0; i < ARRAY_SIZE(tag_base_map); i++) {
        if (tag_base_map[i].tag_type == type) {
            return tag_base_map[i].sense_type;
        }
    }
    return TAG_SENSE_NO;
}

/**
 * Get buffer data according to tag type.
 */
tag_data_buffer_t *get_buffer_by_tag_type(tag_specific_type_t type) {
    if (type == TAG_TYPE_UNDEFINED) {
        return NULL;
    }
    for (int i = 0; i < ARRAY_SIZE(tag_base_map); i++) {
        if (tag_base_map[i].tag_type == type) {
            return tag_base_map[i].data_buffer;
        }
    }
    NRF_LOG_ERROR("no buffer valid for tag type %d.", type);
    return NULL;
}

static int tag_hf_fds_save_size(tag_specific_type_t tag_type) {
    switch (tag_type) {
        case TAG_TYPE_MIFARE_Mini:
        case TAG_TYPE_MIFARE_1024:
        case TAG_TYPE_MIFARE_2048:
        case TAG_TYPE_MIFARE_4096:
            return nfc_tag_mf1_get_fds_save_size(tag_type);
        case TAG_TYPE_MF0ICU1:
        case TAG_TYPE_MF0ICU2:
        case TAG_TYPE_MF0UL11:
        case TAG_TYPE_MF0UL21:
        case TAG_TYPE_NTAG_210:
        case TAG_TYPE_NTAG_212:
        case TAG_TYPE_NTAG_213:
        case TAG_TYPE_NTAG_215:
        case TAG_TYPE_NTAG_216:
            return nfc_tag_mf0_ntag_get_fds_save_size(tag_type);
        case TAG_TYPE_HF14A_4:
            return sizeof(nfc_tag_14a_4_information_t);
        case TAG_TYPE_SEOS:
            return sizeof(nfc_tag_seos_information_t);
        default:
            return 0;
    }
}

const hf_slot_settings_t *tag_emulation_hf_settings(uint8_t slot) {
    return &slotConfig.hf_settings[slot];
}

void tag_emulation_capture_hf_settings(uint8_t slot, tag_specific_type_t type, const uint8_t *buffer) {
    hf_slot_settings_t *settings = &slotConfig.hf_settings[slot];
    uint8_t family = hf_slot_family(type);
    if (family == HF_SLOT_MF1) {
        const nfc_tag_mf1_information_t *info = (const void *)buffer;
        const nfc_tag_mf1_configure_t *cfg = &info->config;
        settings->mf1_mode = hf_slot_write_mode(cfg->mode_block_write);
        settings->mf1_flags = cfg->use_mf1_coll_res | cfg->mode_gen1a_magic << 1 |
            cfg->detection_enable << 2 | cfg->mode_gen2_magic << 3 |
            cfg->field_off_do_reset << 4 | cfg->prng_type << 5;
        uint32_t nonce = nfc_tag_mf1_read_static_nonce_from_buffer(type, buffer);
        for (unsigned i = 0; i < 4; i++) settings->nonce[i] = nonce >> (24 - i * 8);
    } else if (family == HF_SLOT_MF0) {
        const nfc_tag_mf0_ntag_information_t *info = (const void *)buffer;
        settings->mf0_flags = info->config.mode_uid_magic |
            hf_slot_write_mode(info->config.mode_block_write) << 1 | info->config.detection_enable << 4;
    }
    settings->present |= family;
}

static void apply_hf_settings(uint8_t slot, tag_specific_type_t type, uint8_t *buffer) {
    const hf_slot_settings_t *settings = &slotConfig.hf_settings[slot];
    uint8_t family = hf_slot_family(type);
    if (!(settings->present & family)) {
        tag_emulation_capture_hf_settings(slot, type, buffer);
        return;
    }
    if (family == HF_SLOT_MF1) {
        nfc_tag_mf1_information_t *info = (void *)buffer;
        nfc_tag_mf1_configure_t *cfg = &info->config;
        uint8_t flags = settings->mf1_flags;
        cfg->mode_block_write = settings->mf1_mode;
        cfg->use_mf1_coll_res = flags & 1u;
        cfg->mode_gen1a_magic = (flags >> 1) & 1u;
        cfg->detection_enable = (flags >> 2) & 1u;
        cfg->mode_gen2_magic = (flags >> 3) & 1u;
        cfg->field_off_do_reset = (flags >> 4) & 1u;
        cfg->prng_type = (flags >> 5) & 3u;
        uint32_t nonce = 0;
        for (unsigned i = 0; i < 4; i++) nonce = (nonce << 8) | settings->nonce[i];
        nfc_tag_mf1_write_static_nonce_to_buffer(type, buffer, nonce);
    } else if (family == HF_SLOT_MF0) {
        nfc_tag_mf0_ntag_information_t *info = (void *)buffer;
        uint8_t flags = settings->mf0_flags;
        info->config.mode_uid_magic = flags & 1u;
        info->config.mode_block_write = (flags >> 1) & 7u;
        info->config.detection_enable = (flags >> 4) & 1u;
    }
}

void tag_emulation_set_hf_settings(uint8_t slot, const hf_slot_settings_t *settings) {
    slotConfig.hf_settings[slot] = *settings;
    if (m_slot_cache_hf_valid && m_slot_cache_hf_slot == slot)
        apply_hf_settings(slot, m_slot_cache_hf_type, m_slot_scratch_hf);
    if (slot == m_hf_cycle.slot && m_hf_cycle.loaded_type != TAG_TYPE_UNDEFINED) {
        tag_specific_type_t type = m_hf_cycle.loaded_type;
        apply_hf_settings(slot, type, m_tag_data_hf.buffer);
        if (hf_slot_family(type) == HF_SLOT_MF1) {
            nfc_tag_mf1_set_static_nonce_ram(nfc_tag_mf1_read_static_nonce_from_buffer(type, m_tag_data_hf.buffer));
            nfc_tag_14a_set_reset_enable(nfc_tag_mf1_is_field_off_do_reset());
        }
    }
}

void tag_emulation_capture_active_settings(uint8_t family) {
    if (hf_slot_family(m_hf_cycle.loaded_type) == family)
        tag_emulation_capture_hf_settings(m_hf_cycle.slot, m_hf_cycle.loaded_type, m_tag_data_hf.buffer);
}

// Only identity and card memory participate in the dirty check. The emulator configuration
// and the trailing static nonce belong to the slot, even on records written by older firmware.
static void card_crc(tag_specific_type_t type, uint8_t *buffer, int length, uint16_t *crc) {
    uint8_t family = hf_slot_family(type);
    if (!family) {
        calc_14a_crc_lut(buffer, length, (uint8_t *)crc);
        return;
    }
    size_t offset = family == HF_SLOT_MF1 ? offsetof(nfc_tag_mf1_information_t, memory)
                                         : offsetof(nfc_tag_mf0_ntag_information_t, memory);
    uint16_t memory_crc;
    calc_14a_crc_lut(buffer, sizeof(nfc_tag_14a_coll_res_entity_t), (uint8_t *)crc);
    calc_14a_crc_lut(buffer + offset, hf_compact_memory_size(type), (uint8_t *)&memory_crc);
    *crc ^= memory_crc;
}

void tag_emulation_invalidate_slot_hf_cache(uint8_t slot) {
    if (m_slot_cache_hf_valid && m_slot_cache_hf_slot == slot) {
        m_slot_cache_hf_valid = false;
        m_slot_cache_hf_dirty = false;
        m_slot_cache_hf_type = TAG_TYPE_UNDEFINED;
    }
}

ret_code_t tag_emulation_flush_slot_hf_cache(void) {
    if (!m_slot_cache_hf_valid || !m_slot_cache_hf_dirty) {
        return NRF_SUCCESS;
    }
    int save_len = tag_hf_fds_save_size(m_slot_cache_hf_type);
    if (save_len <= 0 || save_len > (int)sizeof(m_slot_scratch_hf)) {
        return NRF_ERROR_INVALID_LENGTH;
    }
    fds_slot_record_map_t map_info;
    get_fds_map_by_slot_sense_type_for_dump(m_slot_cache_hf_slot, TAG_SENSE_HF, &map_info);
    map_info.key = m_slot_cache_hf_key;
    ret_code_t ret = hf_storage_write_card(map_info.id, map_info.key, m_slot_cache_hf_type, (uint16_t)save_len, m_slot_scratch_hf);
    if (ret == NRF_SUCCESS) {
        m_slot_cache_hf_dirty = false;
        device_state_slot_changed(m_slot_cache_hf_slot);
    }
    return ret;
}

ret_code_t tag_emulation_ensure_hf_compact(uint8_t slot, uint16_t key) {
    if (slot >= TAG_MAX_SLOT_NUM) return NRF_ERROR_INVALID_PARAM;
    fds_slot_record_map_t map_info;
    get_fds_map_by_slot_sense_type_for_dump(slot, TAG_SENSE_HF, &map_info);
    map_info.key = key;
    if (hf_storage_is_compact(map_info.id, map_info.key)) {
        return NRF_SUCCESS;
    }
    ret_code_t ret = tag_emulation_flush_slot_hf_cache();
    if (ret != NRF_SUCCESS) return ret;

    tag_specific_type_t tag_hf = key == 2 ? slotConfig.slots[slot].tag_hf : TAG_TYPE_UNDEFINED;
    if (tag_hf == TAG_TYPE_UNDEFINED) {
        tag_slot_specific_type_t types;
        tag_emulation_get_specific_types_by_slot(slot, &types);
        tag_hf = types.tag_hf;
    }
    int save_len = tag_hf_fds_save_size(tag_hf);
    if (save_len <= 0 || save_len > (int)sizeof(m_slot_scratch_hf)) {
        return NRF_ERROR_INVALID_DATA;
    }

    const uint8_t *src = NULL;
    if (slot == tag_emulation_get_slot() && m_hf_cycle.loaded_key == key && m_hf_cycle.loaded_type == tag_hf) {
        src = m_tag_data_hf.buffer;
    } else {
        m_slot_cache_hf_valid = false;
        m_slot_cache_hf_dirty = false;
        memset(m_slot_scratch_hf, 0, sizeof(m_slot_scratch_hf));
        uint16_t length = sizeof(m_slot_scratch_hf);
        if (!hf_storage_read(map_info.id, map_info.key, tag_hf, &length, m_slot_scratch_hf)) {
            return NRF_ERROR_NOT_FOUND;
        }
        if (tag_hf == TAG_TYPE_MIFARE_Mini || tag_hf == TAG_TYPE_MIFARE_1024 ||
            tag_hf == TAG_TYPE_MIFARE_2048 || tag_hf == TAG_TYPE_MIFARE_4096) {
            nfc_tag_mf1_normalize_buffer(tag_hf, m_slot_scratch_hf);
        }
        src = m_slot_scratch_hf;
    }
    return hf_storage_write_card(map_info.id, map_info.key, tag_hf, (uint16_t)save_len, src);
}

tag_data_buffer_t *tag_emulation_get_slot_hf_buffer(uint8_t slot, tag_specific_type_t *type_out, bool write) {
    if (slot >= TAG_MAX_SLOT_NUM) {
        return NULL;
    }
    uint16_t profile_key;
    tag_specific_type_t tag_hf = profile_resolve(slot, TAG_SENSE_HF, slotConfig.slots[slot].tag_hf, &profile_key);
    if (get_sense_type_from_tag_type(tag_hf) != TAG_SENSE_HF) {
        return NULL;
    }
    if (type_out != NULL) {
        *type_out = tag_hf;
    }
    if (slot == tag_emulation_get_slot() &&
        m_hf_cycle.loaded_key == profile_key &&
        m_hf_cycle.loaded_type == tag_hf) {
        return get_buffer_by_tag_type(tag_hf);
    }
    if (!m_slot_cache_hf_valid || m_slot_cache_hf_slot != slot || m_slot_cache_hf_type != tag_hf || m_slot_cache_hf_key != profile_key) {
        if (tag_emulation_flush_slot_hf_cache() != NRF_SUCCESS) {
            return NULL;
        }
        m_slot_cache_hf_valid = false;
        m_slot_cache_hf_dirty = false;
        fds_slot_record_map_t map_info;
        get_fds_map_by_slot_sense_type_for_dump(slot, TAG_SENSE_HF, &map_info);
        map_info.key = profile_key;
        memset(m_slot_scratch_hf, 0, sizeof(m_slot_scratch_hf));
        uint16_t length = sizeof(m_slot_scratch_hf);
        if (!hf_storage_read(map_info.id, map_info.key, tag_hf, &length, m_slot_scratch_hf)) {
            return NULL;
        }
        m_slot_cache_hf_valid = true;
        m_slot_cache_hf_slot = slot;
        m_slot_cache_hf_type = tag_hf;
        m_slot_cache_hf_key = profile_key;
        m_slot_cache_hf_dirty = !hf_storage_is_compact(map_info.id, map_info.key);
        if (hf_slot_family(tag_hf) == HF_SLOT_MF1 && nfc_tag_mf1_normalize_buffer(tag_hf, m_slot_scratch_hf))
            m_slot_cache_hf_dirty = true;
        apply_hf_settings(slot, tag_hf, m_slot_scratch_hf);
    }
    if (write) {
        m_slot_cache_hf_dirty = true;
    }
    return &m_slot_scratch_hf_buf;
}

/**
 * Load data from memory to the emulated card data.
 */
bool tag_emulation_load_by_buffer(tag_specific_type_t tag_type, bool update_crc) {
    // data has been read to buffer,
    // here we load buffer to the emulator to config pwm seq for the activated card slot.
    tag_datas_loadcb_t loader = get_data_loadcb_from_tag_type(tag_type);
    if (loader == NULL) {
        NRF_LOG_INFO("no data loader exists for the tag type.");
        return false;
    }

    tag_data_buffer_t *buffer = get_buffer_by_tag_type(tag_type);
    if (buffer == NULL) {
        return false;
    }

    int length = loader(tag_type, buffer);
    if (length > 0 && get_sense_type_from_tag_type(tag_type) == TAG_SENSE_LF) {
        m_lf_profile_dirty = !update_crc;
    }
    if (length > 0 && update_crc) {
        // afterReadingIsCompleted,WeCanSaveACrcOfTheCurrentDataWhenItIsStoredLater,ItCanBeUsedAsAReferenceForChangesComparison
        card_crc(tag_type, buffer->buffer, length, buffer->crc);
        return true;
    }
    return false;
}

void tag_emulation_restore_lf_sequence(void) {
    if (lf_tag_has_pwm_seq()) {
        return;
    }
    uint8_t slot = tag_emulation_get_slot();
    tag_slot_specific_type_t tag_types;
    tag_emulation_get_specific_types_by_slot(slot, &tag_types);
    if (tag_types.tag_lf == TAG_TYPE_UNDEFINED) {
        return;
    }
    if (lf_tag_restore_profile_sequence(slot)) {
        return;
    }
    tag_emulation_load_by_buffer(tag_types.tag_lf, false);
}

/**
 * Load card data based on tag type.
 */
static void load_data_by_tag_type(uint8_t slot, tag_specific_type_t tag_type) {
    // maybeTheCardSlotIsNotEnabledToUseTheemulationOfThisTypeOfLabel,AndSkipTheDataDirectlyToLoadThisData
    if (tag_type == TAG_TYPE_UNDEFINED) {
        return;
    }

    tag_data_buffer_t *buffer = get_buffer_by_tag_type(tag_type);
    if (buffer == NULL) {
        return;
    }

    tag_sense_type_t sense_type = get_sense_type_from_tag_type(tag_type);

    // get fds record for the card slot
    fds_slot_record_map_t map_info;
    get_fds_map_by_slot_sense_type_for_dump(slot, sense_type, &map_info);

    profile_list_info_t profiles;
    bool has_profiles = profile_list_info(slot, sense_type, &profiles);
    if (sense_type == TAG_SENSE_HF) {
        hf_cycle_stop_runtime();
        m_hf_cycle.active = false;
        m_hf_cycle.slot = slot;
        m_hf_cycle.loaded_key = 0;
        m_hf_cycle.loaded_type = TAG_TYPE_UNDEFINED;
        if (has_profiles) {
            if (profiles.count == 0) return;
            uint16_t start_index = (profiles.mode != PROFILE_MODE_MANUAL && profiles.count > 1)
                ? profile_runtime_pos_get(TAG_SENSE_HF, slot, profiles.count, profiles.selected)
                : profiles.selected;
            tag_type = profile_resolve_index(slot, TAG_SENSE_HF, start_index, tag_type, &map_info.key);
            if (tag_type == TAG_TYPE_UNDEFINED) return;
            m_hf_cycle.active = profiles.count > 1;
            m_hf_cycle.count = profiles.count;
            m_hf_cycle.mode = profiles.mode;
            m_hf_cycle.dwell_steps = profiles.timing_primary;
            m_hf_cycle.silence_steps = profiles.timing_silence;
            m_hf_cycle.index = start_index;
        }
    }
    if (sense_type == TAG_SENSE_LF) {
        m_lf_profile_dirty = false;
    }
    if (sense_type == TAG_SENSE_LF && has_profiles) {
        if (profiles.count == 0) {
            lf_tag_clear_profile_state();
            return;
        }
        uint16_t start_index = (profiles.mode != PROFILE_MODE_MANUAL && profiles.count > 1)
            ? profile_runtime_pos_get(TAG_SENSE_LF, slot, profiles.count, profiles.selected)
            : profiles.selected;
        uint8_t entry[PROFILE_LF_ENTRY_SIZE];
        if (!profile_lf_entry(slot, start_index, entry)) return;
        tag_specific_type_t loaded_type = (tag_specific_type_t)(((uint16_t)entry[0] << 8) | entry[1]);
        memset(buffer->buffer, 0, buffer->length);
        memcpy(buffer->buffer, entry + 2, 16);
        buffer->buffer[LF_CYCLE_MARKER] = 0xC7;
        buffer->buffer[LF_CYCLE_VERSION] = 6;
        buffer->buffer[LF_CYCLE_COUNT] = 1;
        buffer->buffer[LF_CYCLE_BURSTS] = 1;
        memcpy(buffer->buffer + LF_CYCLE_FREQS, entry + 18, 4);
        lf_tag_load_profile_list(slot, profiles.count, start_index, profiles.mode, profiles.timing_primary, profiles.timing_silence);
        int crc_len = lf_tag_data_savecb(loaded_type, buffer);
        if (crc_len <= 0 || crc_len > buffer->length) crc_len = LF_CYCLE_SIZE;
        calc_14a_crc_lut(buffer->buffer, (uint16_t)crc_len, (uint8_t *)buffer->crc);
        return;
    }

    // load data to the buffer according to the card slot currently activated.
    // If the length of data does not match the length of the buffer,
    // it may be caused by the firmware update at this time, the data must be deleted and rebuilt.
    // Old records contain only one UID. Never inherit a previous slot's extension.
    memset(buffer->buffer, 0, buffer->length);
    uint16_t length = buffer->length;
    bool ret = sense_type == TAG_SENSE_HF
        ? hf_storage_read(map_info.id, map_info.key, tag_type, &length, buffer->buffer)
        : fds_read_sync(map_info.id, map_info.key, &length, buffer->buffer);
    if (false == ret) {
        NRF_LOG_INFO("tag slot data no exists.");
        return;
    }
    if (sense_type == TAG_SENSE_HF) {
        if (hf_slot_family(tag_type) == HF_SLOT_MF1) nfc_tag_mf1_normalize_buffer(tag_type, buffer->buffer);
        apply_hf_settings(slot, tag_type, buffer->buffer);
    }
    ret = tag_emulation_load_by_buffer(tag_type, true);
    if (ret) {
        if (sense_type == TAG_SENSE_HF) {
            m_hf_cycle.slot = slot;
            m_hf_cycle.loaded_key = map_info.key;
            m_hf_cycle.loaded_type = tag_type;
        }
        NRF_LOG_INFO("load tag data in slot %d, type %d done.", slot, tag_type);
    }
}

/**
 * Save data according to the type
 */
static ret_code_t save_data_by_tag_type(uint8_t slot, tag_specific_type_t tag_type) {
    // Maybe the card slot is not enabled to use the emulation of this type of label, and skip it directly to save this data
    if (tag_type == TAG_TYPE_UNDEFINED) {
        return NRF_SUCCESS;
    }

    tag_sense_type_t sense_type = get_sense_type_from_tag_type(tag_type);
    fds_slot_record_map_t map_info;
    get_fds_map_by_slot_sense_type_for_dump(slot, sense_type, &map_info);
    profile_list_info_t profiles;
    bool has_profiles = profile_list_info(slot, sense_type, &profiles);
    if (sense_type == TAG_SENSE_LF && has_profiles && !m_lf_profile_dirty) {
        return NRF_SUCCESS;
    }
    if (sense_type == TAG_SENSE_HF) {
        if (slot == m_hf_cycle.slot && m_hf_cycle.loaded_type != TAG_TYPE_UNDEFINED) {
            tag_type = m_hf_cycle.loaded_type;
            map_info.key = m_hf_cycle.loaded_key;
        } else if (slot == m_hf_cycle.slot && m_hf_cycle.loaded_type == TAG_TYPE_UNDEFINED) {
            // No HF record was loaded into RAM for this slot; nothing to save.
            return NRF_SUCCESS;
        } else if (has_profiles && !profile_hf_key(slot, profiles.selected, &map_info.key)) {
            return NRF_ERROR_INVALID_DATA;
        }
    }

    tag_data_buffer_t *buffer = get_buffer_by_tag_type(tag_type);
    if (buffer == NULL) {
        return NRF_ERROR_INVALID_PARAM;
    }

    // The length of the data to be saved by the user should not exceed the size of the global buffer
    int data_byte_length = 0;
    tag_datas_savecb_t fn_savecb = get_data_savecb_from_tag_type(tag_type);
    if (fn_savecb == NULL) {  // Make sure that there is a real estate process
        NRF_LOG_INFO("Tag data saver no impl.");
        return NRF_ERROR_NOT_SUPPORTED;
    }

    data_byte_length = fn_savecb(tag_type, buffer);
    // Make sure to save data, we can judge whether the data has changed through CRC
    if (data_byte_length <= 0) {
        NRF_LOG_INFO("Tag type %d data no save.", tag_type);
        return data_byte_length == 0 ? NRF_SUCCESS : NRF_ERROR_INVALID_DATA;
    }
    // Make sure that the data to be stored is not greater than the size of the current buffer area
    if (data_byte_length > buffer->length) {
        NRF_LOG_ERROR("Tag data save length overflow.", tag_type);
        return NRF_ERROR_INVALID_LENGTH;
    }
    uint16_t crc;
    card_crc(tag_type, buffer->buffer, data_byte_length, &crc);
    bool crc_changed = (crc != *buffer->crc);
    // An unchanged legacy HF record still benefits from opportunistic compact conversion on save.
    if (!crc_changed && (sense_type != TAG_SENSE_HF || hf_storage_is_compact(map_info.id, map_info.key))) {
        NRF_LOG_INFO("Tag slot data no change, length = %d", data_byte_length);
        return NRF_SUCCESS;
    }
    if (!nrf_sdh_is_enabled()) {
        return NRF_ERROR_INVALID_STATE;
    }
    // Call the blocked FDS to write the function, and write the data of the specified field type of the card slot into the Flash
    ret_code_t ret = sense_type == TAG_SENSE_LF && has_profiles
        ? profile_lf_update_selected(slot, tag_type, buffer->buffer, lf_cycle_freq(buffer->buffer, buffer->length, 0))
        : sense_type == TAG_SENSE_HF
        ? hf_storage_write_card(map_info.id, map_info.key, tag_type, data_byte_length, buffer->buffer)
        : fds_write_sync_result(map_info.id, map_info.key, data_byte_length, buffer->buffer);
    if (ret == NRF_SUCCESS) {
        NRF_LOG_INFO("Save tag slot data success.");
        *buffer->crc = crc;
        if (sense_type == TAG_SENSE_LF) {
            m_lf_profile_dirty = false;
        }
        device_state_slot_changed(slot);
    } else if (!crc_changed) {
        // Card RAM did not change and the legacy flash record is still intact:
        // do not block slot switching or standby when opportunistic conversion fails.
        NRF_LOG_WARNING("Legacy HF compact conversion skipped: %d", ret);
        return NRF_SUCCESS;
    } else {
        NRF_LOG_ERROR("Save tag slot data error.");
    }
    return ret;
}

static bool hf_cycle_load_card(uint16_t target_index, bool keep_silent) {
    if (!m_hf_cycle.active || target_index >= m_hf_cycle.count) {
        CRITICAL_REGION_ENTER();
        m_hf_cycle.tap_switch_pending = false;
        if (!keep_silent) nfc_tag_14a_set_silent(false);
        CRITICAL_REGION_EXIT();
        return true;
    }
    CRITICAL_REGION_ENTER();
    m_hf_cycle.loading = true;
    nfc_tag_14a_set_silent(true);
    CRITICAL_REGION_EXIT();

    if (m_hf_cycle.loaded_type != TAG_TYPE_UNDEFINED) {
        ret_code_t save_ret = save_data_by_tag_type(m_hf_cycle.slot, m_hf_cycle.loaded_type);
        if (save_ret == NRF_ERROR_INVALID_STATE && !nrf_sdh_is_enabled()) {
            CRITICAL_REGION_ENTER();
            m_hf_cycle.loading = false;
            CRITICAL_REGION_EXIT();
            return false;
        }
    }
    uint16_t next_key = 0;
    tag_specific_type_t next_type = profile_resolve_index(m_hf_cycle.slot, TAG_SENSE_HF, target_index, TAG_TYPE_UNDEFINED, &next_key);
    if (next_type != TAG_TYPE_UNDEFINED) {
        memset(m_tag_data_hf.buffer, 0, m_tag_data_hf.length);
        fds_slot_record_map_t map_info;
        get_fds_map_by_slot_sense_type_for_dump(m_hf_cycle.slot, TAG_SENSE_HF, &map_info);
        map_info.key = next_key;
        uint16_t length = m_tag_data_hf.length;
        if (hf_storage_read(map_info.id, map_info.key, next_type, &length, m_tag_data_hf.buffer)) {
            apply_hf_settings(m_hf_cycle.slot, next_type, m_tag_data_hf.buffer);
            if (tag_emulation_load_by_buffer(next_type, true)) {
                bool changed = m_hf_cycle.index != target_index;
                m_hf_cycle.index = target_index;
                m_hf_cycle.loaded_key = next_key;
                m_hf_cycle.loaded_type = next_type;
                if (changed) device_state_slot_changed(m_hf_cycle.slot);
            }
        }
    }

    CRITICAL_REGION_ENTER();
    m_hf_cycle.loading = false;
    if (m_hf_cycle.tap_switch_pending && m_hf_cycle.tap_switch_target == target_index) {
        m_hf_cycle.tap_switch_pending = false;
    }
    if (!keep_silent) {
        nfc_tag_14a_set_silent(false);
    }
    CRITICAL_REGION_EXIT();
    return true;
}

static bool hf_cycle_is_detection_paused(void) {
    switch (m_hf_cycle.loaded_type) {
        case TAG_TYPE_MIFARE_Mini:
        case TAG_TYPE_MIFARE_1024:
        case TAG_TYPE_MIFARE_2048:
        case TAG_TYPE_MIFARE_4096:
            return nfc_tag_mf1_is_detection_enable();
        case TAG_TYPE_NTAG_210:
        case TAG_TYPE_NTAG_212:
        case TAG_TYPE_NTAG_213:
        case TAG_TYPE_NTAG_215:
        case TAG_TYPE_NTAG_216:
        case TAG_TYPE_MF0ICU1:
        case TAG_TYPE_MF0ICU2:
        case TAG_TYPE_MF0UL11:
        case TAG_TYPE_MF0UL21:
            return nfc_tag_mf0_ntag_is_detection_enable();
        default:
            return false;
    }
}

void tag_emulation_on_hf_field_detected(void) {
    bool was_present = m_hf_cycle.field_present;
    m_hf_cycle.field_present = true;
    if (hf_cycle_is_detection_paused()) {
        m_hf_cycle.phase = HF_CYCLE_IDLE;
        m_hf_cycle.field_saw_activity = false;
        m_hf_cycle.tap_switch_pending = false;
        m_hf_cycle.timer_expired = false;
        if (m_hf_cycle_timer_created) {
            app_timer_stop(m_hf_cycle_timer);
        }
        return;
    }
    if (m_hf_cycle.active && m_hf_cycle.mode == PROFILE_MODE_PER_FIELD) {
        if (m_hf_cycle.phase == HF_CYCLE_TAP_DEBOUNCE) {
            // Field returned within the debounce window: treat as the same tap.
            m_hf_cycle.phase = HF_CYCLE_IDLE;
            m_hf_cycle.timer_expired = false;
            if (m_hf_cycle_timer_created) {
                app_timer_stop(m_hf_cycle_timer);
            }
        } else {
            m_hf_cycle.field_saw_activity = false;
        }
        return;
    }
    m_hf_cycle.field_saw_activity = false;
    if (m_hf_cycle.active && m_hf_cycle.mode == PROFILE_MODE_WHILE_PRESENT) {
        // A reader may pulse its carrier on every poll. Keep the original
        // deadline, including an expiry that occurred between polls.
        uint32_t gap = app_timer_cnt_diff_compute(app_timer_cnt_get(), m_hf_cycle.field_lost_ticks);
        if (m_hf_cycle.phase != HF_CYCLE_IDLE && (was_present || gap < APP_TIMER_TICKS(HF_CYCLE_FIELD_GAP_MS))) {
            return;
        }
        m_hf_cycle.phase = HF_CYCLE_DWELLING;
        m_hf_cycle.timer_expired = false;
        if (!m_hf_cycle.loading) {
            nfc_tag_14a_set_silent(false);
        }
        if (m_hf_cycle_timer_created) {
            app_timer_stop(m_hf_cycle_timer);
            app_timer_start(m_hf_cycle_timer, APP_TIMER_TICKS((uint32_t)m_hf_cycle.dwell_steps * 100u), NULL);
        }
    }
}

void tag_emulation_on_hf_frame_activity(void) {
    m_hf_cycle.field_saw_activity = true;
}

void tag_emulation_on_hf_field_lost(void) {
    if (m_hf_cycle.active && m_hf_cycle.mode == PROFILE_MODE_WHILE_PRESENT) {
        if (m_hf_cycle.field_present) {
            m_hf_cycle.field_lost_ticks = app_timer_cnt_get();
        }
        m_hf_cycle.field_present = false;
        return;
    }
    m_hf_cycle.field_present = false;
    m_hf_cycle.timer_expired = false;
    if (!m_hf_cycle.loading && !m_hf_cycle.tap_switch_pending) {
        nfc_tag_14a_set_silent(false);
    }
    if (m_hf_cycle.active && m_hf_cycle.mode == PROFILE_MODE_PER_FIELD &&
        m_hf_cycle.field_saw_activity && !m_hf_cycle.tap_switch_pending &&
        !hf_cycle_is_detection_paused()) {
        m_hf_cycle.phase = HF_CYCLE_TAP_DEBOUNCE;
        if (m_hf_cycle_timer_created) {
            app_timer_stop(m_hf_cycle_timer);
            app_timer_start(m_hf_cycle_timer, APP_TIMER_TICKS(HF_CYCLE_FIELD_GAP_MS), NULL);
        }
    } else {
        m_hf_cycle.phase = HF_CYCLE_IDLE;
        if (m_hf_cycle_timer_created) {
            app_timer_stop(m_hf_cycle_timer);
        }
    }
}

void tag_emulation_cycle_process(void) {
    lf_tag_profile_process();

    if (hf_cycle_is_detection_paused()) {
        if (m_hf_cycle.phase != HF_CYCLE_IDLE || m_hf_cycle.tap_switch_pending || m_hf_cycle.timer_expired) {
            if (m_hf_cycle_timer_created) {
                app_timer_stop(m_hf_cycle_timer);
            }
            CRITICAL_REGION_ENTER();
            m_hf_cycle.phase = HF_CYCLE_IDLE;
            m_hf_cycle.field_saw_activity = false;
            m_hf_cycle.tap_switch_pending = false;
            m_hf_cycle.timer_expired = false;
            nfc_tag_14a_set_silent(false);
            CRITICAL_REGION_EXIT();
        }
        return;
    }

    if (m_hf_cycle.tap_switch_pending) {
        uint16_t tap_next = m_hf_cycle.tap_switch_target;
        hf_cycle_load_card(tap_next, false);
        return;
    }

    if (!m_hf_cycle.timer_expired || !m_hf_cycle.field_present) {
        return;
    }

    hf_cycle_phase_t expired_phase = HF_CYCLE_IDLE;
    CRITICAL_REGION_ENTER();
    if (m_hf_cycle.timer_expired && m_hf_cycle.field_present) {
        expired_phase = m_hf_cycle.phase;
        m_hf_cycle.timer_expired = false;
    }
    CRITICAL_REGION_EXIT();

    bool has_silence = expired_phase == HF_CYCLE_DWELLING && m_hf_cycle.silence_steps > 0;
    if (expired_phase == HF_CYCLE_DWELLING) {
        uint16_t next = (uint16_t)((m_hf_cycle.index + 1u) % m_hf_cycle.count);
        if (has_silence) {
            TAG_FIELD_LED_OFF();
        }
        if (!hf_cycle_load_card(next, has_silence)) {
            m_hf_cycle.timer_expired = true;
            return;
        }
        profile_runtime_pos_set(TAG_SENSE_HF, m_hf_cycle.slot, next);
    } else if (expired_phase != HF_CYCLE_SILENCE) {
        return;
    }

    CRITICAL_REGION_ENTER();
    m_hf_cycle.phase = has_silence ? HF_CYCLE_SILENCE : HF_CYCLE_DWELLING;
    if (expired_phase == HF_CYCLE_SILENCE) {
        nfc_tag_14a_set_silent(false);
        set_slot_light_color(RGB_GREEN);
        if (m_hf_cycle.field_present) {
            TAG_FIELD_LED_ON();
        }
    }
    if (m_hf_cycle_timer_created) {
        uint32_t steps = has_silence ? m_hf_cycle.silence_steps : m_hf_cycle.dwell_steps;
        app_timer_stop(m_hf_cycle_timer);
        app_timer_start(m_hf_cycle_timer, APP_TIMER_TICKS(steps * 100u), NULL);
    }
    CRITICAL_REGION_EXIT();
}

void tag_emulation_get_hf_profile_pos(uint8_t slot, uint16_t count, uint8_t mode, uint16_t selected, uint16_t *index_out, bool *emulating_out) {
    bool is_active = slot == tag_emulation_get_slot();
    *emulating_out = is_active && m_hf_cycle.field_present;
    if (count == 0) {
        *index_out = 0;
        return;
    }
    if (mode == PROFILE_MODE_MANUAL || count <= 1) {
        *index_out = selected < count ? selected : 0;
        return;
    }
    if (is_active && m_hf_cycle.active && m_hf_cycle.slot == slot) {
        uint16_t idx = m_hf_cycle.tap_switch_pending ? m_hf_cycle.tap_switch_target : m_hf_cycle.index;
        *index_out = idx < count ? idx : 0;
        return;
    }
    *index_out = profile_runtime_pos_get(TAG_SENSE_HF, slot, count, selected < count ? selected : 0);
}

/**
 * Delete data according to the type
 */
static void delete_data_by_tag_type(uint8_t slot, tag_sense_type_t sense_type) {
    if (sense_type == TAG_SENSE_NO) {
        return;
    }
    fds_slot_record_map_t map_info;
    get_fds_map_by_slot_sense_type_for_dump(slot, sense_type, &map_info);
    int count = fds_delete_sync(map_info.id, map_info.key);
    NRF_LOG_INFO("Slot %d delete sense type %d data, record count: %d", slot, sense_type, count);
}

/**
 * Load the emulation card data data. Note that loading is just data operation,
 * Start the analog card, please call tag_emulation_sense_run function, otherwise you will not sensor the field event
 */
void tag_emulation_load_data(void) {
    uint8_t slot = tag_emulation_get_slot();
    tag_slot_specific_type_t types;
    tag_emulation_get_specific_types_by_slot(slot, &types);
    if (types.tag_hf == TAG_TYPE_UNDEFINED) {
        hf_cycle_stop_runtime();
        m_hf_cycle.active = false;
        m_hf_cycle.slot = slot;
        m_hf_cycle.loaded_key = 0;
        m_hf_cycle.loaded_type = TAG_TYPE_UNDEFINED;
    } else {
        load_data_by_tag_type(slot, types.tag_hf);
    }
    if (types.tag_lf == TAG_TYPE_UNDEFINED) {
        lf_tag_clear_profile_state();
    } else {
        load_data_by_tag_type(slot, types.tag_lf);
    }
}

ret_code_t tag_emulation_append_lf(uint8_t slot, tag_specific_type_t type, const uint8_t *id) {
    return profile_append_lf(slot, slotConfig.slots[slot].tag_lf, type, id);
}

ret_code_t tag_emulation_append_hf(uint8_t slot, tag_specific_type_t type, const nfc_tag_14a_coll_res_entity_t *identity) {
    int length = tag_hf_fds_save_size(type);
    if (length <= 0 || length > (int)sizeof(m_slot_scratch_hf)) return NRF_ERROR_INVALID_PARAM;

    // The scratch buffer can hold a different slot's cached card.
    ret_code_t result = tag_emulation_flush_slot_hf_cache();
    if (result != NRF_SUCCESS) return result;
    tag_emulation_invalidate_slot_hf_cache(m_slot_cache_hf_slot);
    hf_slot_settings_t previous = slotConfig.hf_settings[slot];
    uint8_t *data = m_slot_scratch_hf;
    memset(data, 0, sizeof(m_slot_scratch_hf));
    const uint8_t *uid = identity->uid;
    uint8_t family = hf_slot_family(type);
    if (family == HF_SLOT_MF1) {
        nfc_tag_mf1_init_defaults(type, data);
        nfc_tag_mf1_information_t *info = (void *)data;
        apply_hf_settings(slot, type, data);
        info->config.use_mf1_coll_res = false;
        info->config.detection_enable = true;
        if (identity->size == NFC_TAG_14A_UID_SINGLE_SIZE) {
            uint8_t *block = info->memory[0];
            memcpy(block, uid, 4);
            block[4] = uid[0] ^ uid[1] ^ uid[2] ^ uid[3];
            block[5] = identity->sak[0];
            memcpy(block + 6, identity->atqa, 2);
        }
    } else if (family == HF_SLOT_MF0) {
        nfc_tag_mf0_ntag_init_defaults(type, data);
        nfc_tag_mf0_ntag_information_t *info = (void *)data;
        apply_hf_settings(slot, type, data);
        info->config.detection_enable = true;
        if (identity->size == NFC_TAG_14A_UID_DOUBLE_SIZE) {
            memcpy(info->memory[0], uid, 3);
            info->memory[0][3] = NFC_TAG_14A_CASCADE_CT ^ uid[0] ^ uid[1] ^ uid[2];
            memcpy(info->memory[1], uid + 3, 4);
            info->memory[2][0] = uid[3] ^ uid[4] ^ uid[5] ^ uid[6];
        }
    } else if (type != TAG_TYPE_HF14A_4) {
        return NRF_ERROR_INVALID_PARAM;
    }
    memcpy(data, identity, sizeof(*identity));
    result = profile_append_hf(slot, slotConfig.slots[slot].tag_hf, type, length, data);
    if (result == NRF_SUCCESS) tag_emulation_capture_hf_settings(slot, type, data);
    else slotConfig.hf_settings[slot] = previous;
    return result;
}

/**
 *Save the emulated card configuration data. At the right time, this function should be called for data preservation of data
 */
static ret_code_t tag_emulation_save_data(void) {
    uint8_t slot = tag_emulation_get_slot();
    tag_slot_specific_type_t types;
    tag_emulation_get_specific_types_by_slot(slot, &types);
    ret_code_t hf_result = save_data_by_tag_type(slot, types.tag_hf);
    ret_code_t lf_result = save_data_by_tag_type(slot, types.tag_lf);
    return hf_result != NRF_SUCCESS ? hf_result : lf_result;
}

/**
 * @brief Get the type of labeling of the emulation card from the corresponding card slot.
 *
 * @param slot Card slot
 * @param tag_type Label
 */
void tag_emulation_get_specific_types_by_slot(uint8_t slot, tag_slot_specific_type_t *tag_types) {
    uint16_t key;
    tag_types->tag_hf = profile_resolve(slot, TAG_SENSE_HF, slotConfig.slots[slot].tag_hf, &key);
    tag_types->tag_lf = profile_resolve(slot, TAG_SENSE_LF, slotConfig.slots[slot].tag_lf, &key);
}

/**
 * Delete the data specified by a card slot, if it is the current activated card slot data, we also need to dynamically close the emulation of this card
 */
void tag_emulation_delete_data(uint8_t slot, tag_sense_type_t sense_type) {
    profile_list_forget(slot, sense_type);
    if (sense_type == TAG_SENSE_HF) {
        tag_emulation_invalidate_slot_hf_cache(slot);
    }
    // delete data
    delete_data_by_tag_type(slot, sense_type);
    // Close the corresponding card type of the corresponding card slot
    switch (sense_type) {
        case TAG_SENSE_HF: {
            slotConfig.slots[slot].tag_hf = TAG_TYPE_UNDEFINED;
            slotConfig.hf_settings[slot] = (hf_slot_settings_t){0};
            slotConfig.slots[slot].enabled_hf = false;
            slotConfig.slots[slot].color_hf = 0;
            slotConfig.color_from_card_hf &= (uint8_t)~(1u << slot);
        }
        break;
        case TAG_SENSE_LF: {
            slotConfig.slots[slot].tag_lf = TAG_TYPE_UNDEFINED;
            slotConfig.slots[slot].enabled_lf = false;
            slotConfig.slots[slot].color_lf = 0;
            slotConfig.color_from_card_lf &= (uint8_t)~(1u << slot);
        }
        break;
        default:
            break;
    }
    // If the deleted card slot data is currently activated (being emulated), we also need to make dynamic shutdown
    if (slotConfig.active_slot == slot) {
        if (sense_type == TAG_SENSE_LF) {
            lf_tag_clear_profile_state();
        } else if (sense_type == TAG_SENSE_HF) {
            m_hf_cycle.loaded_type = TAG_TYPE_UNDEFINED;
            m_hf_cycle.loaded_key = 0;
        }
        tag_emulation_sense_switch(sense_type, false);
    }
}

/**
 * Set the data of a card slot to the preset data from the factory
 */
bool tag_emulation_factory_data(uint8_t slot, tag_specific_type_t tag_type) {
    profile_list_info_t profiles;
    if (profile_list_info(slot, get_sense_type_from_tag_type(tag_type), &profiles)) return false;
    tag_datas_factory_t factory = get_data_factory_from_tag_type(tag_type);
    // The process of implementing the data formatting data!
    if (factory != NULL && factory(slot, tag_type)) {
        profile_list_forget(slot, get_sense_type_from_tag_type(tag_type));
        if (get_sense_type_from_tag_type(tag_type) == TAG_SENSE_HF) {
            tag_emulation_invalidate_slot_hf_cache(slot);
        }
        // If the current data card slot number currently set is the current activated card slot, then we need to update to the memory
        if (tag_emulation_get_slot() == slot) {
            load_data_by_tag_type(slot, tag_type);
        }
        return true;
    }
    return false;
}

/**
 * Switch field induction monitoring status
 * @param enable: Whether to make the field induction
 */
static void tag_emulation_sense_switch_all(bool enable) {
    uint8_t slot = tag_emulation_get_slot();
    tag_slot_specific_type_t types;
    tag_emulation_get_specific_types_by_slot(slot, &types);
    // NRF_LOG_INFO("Slot %d tag type hf %d, lf %d", slot, slotConfig.slots[slot].tag_hf, slotConfig.slots[slot].tag_lf);
    if (enable && (slotConfig.slots[slot].enabled_hf) && (types.tag_hf != TAG_TYPE_UNDEFINED)) {
        nfc_tag_14a_sense_switch(true);
    } else {
        hf_cycle_stop_runtime();
        nfc_tag_14a_sense_switch(false);
    }
    if (enable && (slotConfig.slots[slot].enabled_lf) && (types.tag_lf != TAG_TYPE_UNDEFINED)) {
        tag_emulation_restore_lf_sequence();
        lf_tag_125khz_sense_switch(true);
    } else {
        lf_tag_125khz_sense_switch(false);
    }
}

/**
 * Switch field induction monitoring status
 * @param type: Field sensor type
 * @param enable: Whether to enable this type of field induction
 */
void tag_emulation_sense_switch(tag_sense_type_t type, bool enable) {
    uint8_t slot = tag_emulation_get_slot();
    tag_slot_specific_type_t types;
    tag_emulation_get_specific_types_by_slot(slot, &types);
    // Check the parameters, not allowed to switch non -normal field
    switch (type) {
        case TAG_SENSE_NO:
            APP_ERROR_CHECK(NRF_ERROR_INVALID_PARAM);
            break;
        case TAG_SENSE_HF:
            if (enable && (slotConfig.slots[slot].enabled_hf) &&
                    (types.tag_hf != TAG_TYPE_UNDEFINED)) {
                nfc_tag_14a_sense_switch(true);
            } else {
                hf_cycle_stop_runtime();
                nfc_tag_14a_sense_switch(false);
            }
            break;
        case TAG_SENSE_LF:
            if (enable && (slotConfig.slots[slot].enabled_lf) &&
                    (types.tag_lf != TAG_TYPE_UNDEFINED)) {
                tag_emulation_restore_lf_sequence();
                lf_tag_125khz_sense_switch(true);
            } else {
                lf_tag_125khz_sense_switch(false);
            }
            break;
    }
}

static void tag_emulation_migrate_slot_config_v0_to_v8(void) {
    // Copy old slotConfig content
    uint8_t tmpbuf[sizeof(slotConfig)];
    memcpy(tmpbuf, (uint8_t *)&slotConfig, sizeof(tmpbuf));
    NRF_LOG_INFO("Migrating slotConfig v0...");
    NRF_LOG_HEXDUMP_INFO(tmpbuf, sizeof(tmpbuf));
    // Populate new slotConfig struct
    slotConfig.version = TAG_SLOT_CONFIG_CURRENT_VERSION;
    slotConfig.active_slot = tmpbuf[0];
    for (uint8_t i = 0; i < ARRAYLEN(slotConfig.slots); i++) {
        bool enabled = tmpbuf[4 + (i * 4)] & 1;

        slotConfig.slots[i].tag_hf = tmpbuf[4 + (i * 4) + 2];
        for (uint8_t j = 0; j < ARRAYLEN(tag_specific_type_old2new_hf_values); j++) {
            if (slotConfig.slots[i].tag_hf == tag_specific_type_old2new_hf_values[j][0]) {
                slotConfig.slots[i].tag_hf = tag_specific_type_old2new_hf_values[j][1];
            }
        }
        slotConfig.slots[i].enabled_hf = slotConfig.slots[i].tag_hf != TAG_TYPE_UNDEFINED ? enabled : false;
        NRF_LOG_INFO("Slot %i HF: %02X->%04X enabled:%i", i, tmpbuf[4 + (i * 4) + 2], slotConfig.slots[i].tag_hf, slotConfig.slots[i].enabled_hf);

        slotConfig.slots[i].tag_lf = tmpbuf[4 + (i * 4) + 3];
        for (uint8_t j = 0; j < ARRAYLEN(tag_specific_type_old2new_lf_values); j++) {
            if (slotConfig.slots[i].tag_lf == tag_specific_type_old2new_lf_values[j][0]) {
                slotConfig.slots[i].tag_lf = tag_specific_type_old2new_lf_values[j][1];
            }
        }
        slotConfig.slots[i].enabled_lf = slotConfig.slots[i].tag_lf != TAG_TYPE_UNDEFINED ? enabled : false;
        NRF_LOG_INFO("Slot %i LF: %02X->%04X enabled:%i", i, tmpbuf[4 + (i * 4) + 3], slotConfig.slots[i].tag_lf, slotConfig.slots[i].enabled_lf);
    }
}

static void tag_emulation_migrate_slot_config_v8_to_v9(void) {
    NRF_LOG_INFO("Migrating slotConfig v8...");
    // The color bits were unused padding before v9, and the v0->v8 migration left old data there
    for (uint8_t i = 0; i < ARRAYLEN(slotConfig.slots); i++) {
        slotConfig.slots[i].color_hf = 0;
        slotConfig.slots[i].color_lf = 0;
    }
    slotConfig.version = TAG_SLOT_CONFIG_CURRENT_VERSION;
}

static void tag_emulation_migrate_slot_config_v9_to_v10(void) {
    NRF_LOG_INFO("Migrating slotConfig v9...");
    // Bytes 2..3 were unused alignment padding before v10
    slotConfig.color_from_card_hf = 0;
    slotConfig.color_from_card_lf = 0;
    slotConfig.version = TAG_SLOT_CONFIG_CURRENT_VERSION;
}

// Prefer the persisted selection, then the first card of the other family. Read only;
// the original records remain valid even if saving the expanded slot config fails.
static void migrate_hf_settings(uint8_t slot) {
    profile_list_info_t list = {0};
    bool stored = profile_list_info(slot, TAG_SENSE_HF, &list);
    uint16_t count = stored ? list.count : 1;
    for (uint16_t i = 0; i < count; i++) {
        uint16_t index = i == 0 ? list.selected : (i <= list.selected ? i - 1 : i);
        uint16_t key;
        tag_specific_type_t type = profile_resolve_index(slot, TAG_SENSE_HF, index, slotConfig.slots[slot].tag_hf, &key);
        uint8_t family = hf_slot_family(type);
        if (!family || (slotConfig.hf_settings[slot].present & family)) continue;
        uint16_t length = sizeof(m_slot_scratch_hf);
        if (!hf_storage_read(0x1100u + slot, key, type, &length, m_slot_scratch_hf)) continue;
        if (family == HF_SLOT_MF1) nfc_tag_mf1_normalize_buffer(type, m_slot_scratch_hf);
        tag_emulation_capture_hf_settings(slot, type, m_slot_scratch_hf);
        if (slotConfig.hf_settings[slot].present == (HF_SLOT_MF1 | HF_SLOT_MF0)) break;
    }
}

static void tag_emulation_migrate_slot_config_v10_to_v11(void) {
    memset(slotConfig.hf_settings, 0, sizeof(slotConfig.hf_settings));
    for (uint8_t slot = 0; slot < TAG_MAX_SLOT_NUM; slot++) migrate_hf_settings(slot);
    slotConfig.version = TAG_SLOT_CONFIG_CURRENT_VERSION;
}

static void tag_emulation_migrate_slot_config(void) {
    switch (slotConfig.version) {
        case 0:
        case 1:
        case 2:
        case 3:
        case 4:
        case 5:
        case 6:
        case 7:
            tag_emulation_migrate_slot_config_v0_to_v8();
        case 8:
            tag_emulation_migrate_slot_config_v8_to_v9();
        case 9:
            tag_emulation_migrate_slot_config_v9_to_v10();
        case 10:
            tag_emulation_migrate_slot_config_v10_to_v11();

            /*
             * Add new migration steps ABOVE THIS COMMENT
             * `tag_emulation_save_config()` and `break` statements should only be used on the last migration step, all the previous steps must fall
             * through to the next case.
             */

            tag_emulation_save_config();
        case TAG_SLOT_CONFIG_CURRENT_VERSION:
            break;
        default:
            NRF_LOG_ERROR("Unsupported slotConfig migration attempted! (%d -> %d)", slotConfig.version, TAG_SLOT_CONFIG_CURRENT_VERSION);
            break;
    }
}

/**
 * Load the emulated card configuration data, note that loading is just a card slot configuration
 */
static void tag_emulation_load_config(void) {
    uint16_t length = sizeof(slotConfig);
    // Read the card slot configuration data
    bool ret = fds_read_sync(FDS_EMULATION_CONFIG_FILE_ID, FDS_EMULATION_CONFIG_RECORD_KEY, &length, (uint8_t *)&slotConfig);
    if (ret) {
        // After the reading is completed, we will save a BCC of the current configuration. When it is stored later, it can be used as a reference for the contrast between changes.
        calc_14a_crc_lut((uint8_t *)&slotConfig, length, (uint8_t *)&m_slot_config_crc);
        NRF_LOG_INFO("Load tag slot config done.");
        if (slotConfig.version < TAG_SLOT_CONFIG_CURRENT_VERSION) {  // old slotConfig, need to migrate
            tag_emulation_migrate_slot_config();
        }
    } else {
        NRF_LOG_INFO("Tag slot config does not exist.");
        for (uint8_t slot = 0; slot < TAG_MAX_SLOT_NUM; slot++) migrate_hf_settings(slot);
    }
}

/**
 * Save the emulated card configuration data
 */
static ret_code_t tag_emulation_save_config(void) {
    // We are configured the card slot configuration, and we need to calculate the current card slot configuration CRC code to judge whether the data below is updated
    uint16_t new_calc_crc;
    calc_14a_crc_lut((uint8_t *)&slotConfig, sizeof(slotConfig), (uint8_t *)&new_calc_crc);
    if (new_calc_crc != m_slot_config_crc) {  // Before saving, make sure that the card slot configuration has changed
        NRF_LOG_INFO("Save tag slot config start.");
        ret_code_t ret = fds_write_sync_result(FDS_EMULATION_CONFIG_FILE_ID, FDS_EMULATION_CONFIG_RECORD_KEY, sizeof(slotConfig), (uint8_t *)&slotConfig);
        if (ret == NRF_SUCCESS) {
            NRF_LOG_INFO("Save tag slot config success.");
            m_slot_config_crc = new_calc_crc;
        } else {
            NRF_LOG_ERROR("Save tag slot config error.");
            return ret;
        }
    } else {
        NRF_LOG_INFO("Tag slot config no change.");
    }
    return NRF_SUCCESS;
}

/**
 * Start tag emulation
 */
void tag_emulation_sense_run(void) {
    tag_emulation_sense_switch_all(true);
}

/**
 * Stop the tag emulation. Note that this function will absolutely block NFC-related events, including awakening MCU
 * If you still need to be awakened by NFC after the MCU is required, please do not call this function
 */
void tag_emulation_sense_end(void) {
    TAG_FIELD_LED_OFF();
    tag_emulation_sense_switch_all(false);
}

void tag_emulation_peek_active_sense(bool *hf_enabled, bool *lf_enabled) {
    tag_slot_config_t cfg ALIGN_U32 = slotConfig;
    uint16_t length = sizeof(cfg);
    fds_read_sync(FDS_EMULATION_CONFIG_FILE_ID, FDS_EMULATION_CONFIG_RECORD_KEY, &length, (uint8_t *)&cfg);
    uint8_t slot = cfg.active_slot < TAG_MAX_SLOT_NUM ? cfg.active_slot : 0;
    uint16_t key;
    tag_specific_type_t hf = profile_resolve(slot, TAG_SENSE_HF, cfg.slots[slot].tag_hf, &key);
    tag_specific_type_t lf = profile_resolve(slot, TAG_SENSE_LF, cfg.slots[slot].tag_lf, &key);
    *hf_enabled = cfg.slots[slot].enabled_hf && hf != TAG_TYPE_UNDEFINED;
    *lf_enabled = cfg.slots[slot].enabled_lf && lf != TAG_TYPE_UNDEFINED;
}

/**
 * Initialized tag emulation
 */
void tag_emulation_init(void) {
    if (!m_hf_cycle_timer_created) {
        APP_ERROR_CHECK(app_timer_create(&m_hf_cycle_timer, APP_TIMER_MODE_SINGLE_SHOT, hf_cycle_timer_handler));
        m_hf_cycle_timer_created = true;
    }
    tag_emulation_load_config();  // Configuration of loading the card slot of the emulation card
    tag_emulation_load_data();    // Load the data of the emulated card
}

/**
 * Save the tag data (written from RAM to Flash)
 */
ret_code_t tag_emulation_save(void) {
    ret_code_t cache_result = tag_emulation_flush_slot_hf_cache();
    ret_code_t data_result = tag_emulation_save_data();
    if (cache_result != NRF_SUCCESS) return cache_result;
    if (data_result != NRF_SUCCESS) return data_result;
    return tag_emulation_save_config();
}

/**
 * Get the currently activated card slot index
 */
uint8_t tag_emulation_get_slot(void) {
    return slotConfig.active_slot;
}

/**
 * Set the currently activated card slot index
 */
void tag_emulation_set_slot(uint8_t index) {
    slotConfig.active_slot = index;  // Re -set to the new switched card slot
    rgb_marquee_reset();             // force animation color refresh according to new slot
}

/**
 * Switch to the card slot of the specified index, this function will automatically complete the data loading
 */
ret_code_t tag_emulation_change_slot(uint8_t index, bool sense_disable) {
    ret_code_t ret = tag_emulation_flush_slot_hf_cache();
    if (ret != NRF_SUCCESS) return ret;
    if (sense_disable) {
        // Turn off the analog card to avoid triggering the emulation when switching the card slot
        tag_emulation_sense_end();
    }
    ret = tag_emulation_save_data();
    if (ret != NRF_SUCCESS) {
        if (sense_disable) {
            tag_emulation_sense_run();
        }
        return ret;
    }
    tag_emulation_invalidate_slot_hf_cache(index);
    g_is_tag_emulating = false;     // Reset the emulating flag
    tag_emulation_set_slot(index);  // Update the index of the activated card slot
    tag_emulation_load_data();      // Then reload the data of the card slot
    if (sense_disable) {
        // According to the configuration of the new card slot, the monitoring status of our update
        tag_emulation_sense_run();
    }
    return NRF_SUCCESS;
}

/**
 * Determine whether the specified card slot is enabled
 */
bool is_slot_enabled(uint8_t slot, tag_sense_type_t sense_type) {
    if (sense_type == TAG_SENSE_LF) {
        return slotConfig.slots[slot].enabled_lf;
    }
    if (sense_type == TAG_SENSE_HF) {
        return slotConfig.slots[slot].enabled_hf;
    }
    return false;
}

/**
 * Set whether the specified card slot is enabled
 */
void tag_emulation_slot_set_enable(uint8_t slot, tag_sense_type_t sense_type, bool enable) {
    // Set the capacity of the corresponding card slot directly
    if (sense_type == TAG_SENSE_LF) {
        slotConfig.slots[slot].enabled_lf = enable;
    }
    if (sense_type == TAG_SENSE_HF) {
        slotConfig.slots[slot].enabled_hf = enable;
    }
}

static uint16_t rgb888_to_rgb555(uint32_t rgb) {
    // RGB888 -> RGB555, rounding to the nearest level
    uint16_t r = ((((rgb >> 16) & 0xFF) * 31) + 127) / 255;
    uint16_t g = ((((rgb >> 8) & 0xFF) * 31) + 127) / 255;
    uint16_t b = (((rgb & 0xFF) * 31) + 127) / 255;
    return (uint16_t)((r << 10) | (g << 5) | b);
}

static bool slot_color_from_card(uint8_t slot, tag_sense_type_t sense_type) {
    if (slot >= TAG_MAX_SLOT_NUM) return false;
    uint8_t mask = (uint8_t)(1u << slot);
    if (sense_type == TAG_SENSE_HF) return (slotConfig.color_from_card_hf & mask) != 0;
    if (sense_type == TAG_SENSE_LF) return (slotConfig.color_from_card_lf & mask) != 0;
    return false;
}

static void slot_set_color_from_card(uint8_t slot, tag_sense_type_t sense_type, bool enable) {
    if (slot >= TAG_MAX_SLOT_NUM) return;
    uint8_t mask = (uint8_t)(1u << slot);
    if (sense_type == TAG_SENSE_HF) {
        if (enable) slotConfig.color_from_card_hf |= mask;
        else slotConfig.color_from_card_hf &= (uint8_t)~mask;
    } else if (sense_type == TAG_SENSE_LF) {
        if (enable) slotConfig.color_from_card_lf |= mask;
        else slotConfig.color_from_card_lf &= (uint8_t)~mask;
    }
}

/**
 * Get the LED color of the card in the slot as 0xRRGGBB, 0 if not set
 */
uint32_t tag_emulation_slot_get_color(uint8_t slot, tag_sense_type_t sense_type) {
    if (slot_color_from_card(slot, sense_type)) {
        uint32_t card_rgb = profile_active_color(slot, sense_type);
        if (card_rgb != 0) {
            return card_rgb;
        }
    }
    uint16_t c = 0;
    if (sense_type == TAG_SENSE_HF) {
        c = slotConfig.slots[slot].color_hf;
    } else if (sense_type == TAG_SENSE_LF) {
        c = slotConfig.slots[slot].color_lf;
    }
    // RGB555 -> RGB888, replicating the top bits so 0x1F maps to 0xFF
    uint32_t r = (c >> 10) & 0x1F, g = (c >> 5) & 0x1F, b = c & 0x1F;
    r = (r << 3) | (r >> 2);
    g = (g << 3) | (g >> 2);
    b = (b << 3) | (b >> 2);
    return (r << 16) | (g << 8) | b;
}

/**
 * Set the LED color (0xRRGGBB) of the card in the slot, 0 resets it to the legacy HF/LF color
 */
void tag_emulation_slot_set_color(uint8_t slot, tag_sense_type_t sense_type, uint32_t rgb) {
    slot_set_color_from_card(slot, sense_type, false);
    uint16_t c = rgb888_to_rgb555(rgb);
    if (sense_type == TAG_SENSE_HF) {
        slotConfig.slots[slot].color_hf = c;
    } else if (sense_type == TAG_SENSE_LF) {
        slotConfig.slots[slot].color_lf = c;
    }
}

tag_slot_color_mode_t tag_emulation_slot_get_color_mode(uint8_t slot, tag_sense_type_t sense_type) {
    if (slot_color_from_card(slot, sense_type)) {
        return SLOT_COLOR_MODE_CARD;
    }
    uint16_t c = 0;
    if (sense_type == TAG_SENSE_HF) c = slotConfig.slots[slot].color_hf;
    else if (sense_type == TAG_SENSE_LF) c = slotConfig.slots[slot].color_lf;
    return c != 0 ? SLOT_COLOR_MODE_CUSTOM : SLOT_COLOR_MODE_DEFAULT;
}

void tag_emulation_slot_set_color_mode(uint8_t slot, tag_sense_type_t sense_type, tag_slot_color_mode_t mode, uint32_t rgb) {
    uint16_t c = (mode == SLOT_COLOR_MODE_DEFAULT) ? 0 : rgb888_to_rgb555(rgb);
    slot_set_color_from_card(slot, sense_type, mode == SLOT_COLOR_MODE_CARD);
    if (sense_type == TAG_SENSE_HF) {
        slotConfig.slots[slot].color_hf = c;
    } else if (sense_type == TAG_SENSE_LF) {
        slotConfig.slots[slot].color_lf = c;
    }
}

static bool is_slot_active_for_cycle(uint8_t slot) {
    tag_slot_specific_type_t types;
    tag_emulation_get_specific_types_by_slot(slot, &types);
    return (slotConfig.slots[slot].enabled_hf && types.tag_hf != TAG_TYPE_UNDEFINED) ||
           (slotConfig.slots[slot].enabled_lf && types.tag_lf != TAG_TYPE_UNDEFINED);
}

/**
 * Find the next valid card slot
 */
uint8_t tag_emulation_slot_find_next(uint8_t slot_now) {
    uint8_t start_slot = (slot_now + 1 == TAG_MAX_SLOT_NUM) ? 0 : slot_now + 1;
    for (uint8_t i = start_slot;;) {
        if (i == slot_now) return slot_now;                  // No other activated card slots were found after a loop
        if (is_slot_active_for_cycle(i)) return i;           // Check whether the card slot that is currently traversed is enabled
        i++;
        if (i == TAG_MAX_SLOT_NUM) {  // Continue the next cycle
            i = 0;
        }
    }
    return slot_now;  // If you cannot find it, the specified return value of the pass is returned by default
}

/**
 * Find the previous valid card slot
 */
uint8_t tag_emulation_slot_find_prev(uint8_t slot_now) {
    uint8_t start_slot = (slot_now == 0) ? (TAG_MAX_SLOT_NUM - 1) : slot_now - 1;
    for (uint8_t i = start_slot;;) {
        if (i == slot_now) return slot_now;                  // No other activated card slots were found after a loop
        if (is_slot_active_for_cycle(i)) return i;           // Check whether the card slot that is currently traversed is enabled
        if (i == 0) {                                        // Continue the next cycle
            i = TAG_MAX_SLOT_NUM - 1;
        } else {
            i--;
        }
    }
    return slot_now;  // If you cannot find it, the specified return value of the pass is returned by default
}

/**
 * Set the card specified by the specified card slot card slot card type card to the specified type
 */
void tag_emulation_change_type(uint8_t slot, tag_specific_type_t tag_type) {
    tag_sense_type_t sense_type = get_sense_type_from_tag_type(tag_type);
    profile_list_info_t profiles;
    if (profile_list_info(slot, sense_type, &profiles)) return;
    NRF_LOG_INFO("sense type = %d", sense_type);
    switch (sense_type) {
        case TAG_SENSE_LF: {
            slotConfig.slots[slot].tag_lf = tag_type;
            break;
        }
        case TAG_SENSE_HF: {
            tag_emulation_invalidate_slot_hf_cache(slot);
            slotConfig.slots[slot].tag_hf = tag_type;
            break;
        }
        default:
            break;  // never happen
    }
    NRF_LOG_INFO("tag type = %d", tag_type);
    // After the update is completed, we need to notify the relevant data in the update of the memory
    if (sense_type != TAG_SENSE_NO && tag_emulation_get_slot() == slot) {
        load_data_by_tag_type(slot, tag_type);
        NRF_LOG_INFO("reload data success.");
    }
}

/**
 * The factory initialization function of the card emulation.
 * Defaults to a dual-frequency card in slot 1, a hf M1 card in slot 2, and a lf em410x card in slot 3.
 */
void tag_emulation_factory_init(void) {
    fds_slot_record_map_t map_info;

    // Initialized a dual -frequency card in the card slot, if there is no historical record, it is a new state of factory.
    if (slotConfig.slots[0].enabled_hf && slotConfig.slots[0].tag_hf == TAG_TYPE_MIFARE_1024) {
        // Initialize a high -frequency M1 card in the card slot 1, if it does not exist.
        get_fds_map_by_slot_sense_type_for_dump(0, TAG_SENSE_HF, &map_info);
        if (!fds_is_exists(map_info.id, map_info.key)) {
            tag_emulation_factory_data(0, slotConfig.slots[0].tag_hf);
        }
    }

    if (slotConfig.slots[0].enabled_lf && slotConfig.slots[0].tag_lf == TAG_TYPE_EM410X) {
        // Initialize a low -frequency EM410X card in slot 1, if it does not exist.
        get_fds_map_by_slot_sense_type_for_dump(0, TAG_SENSE_LF, &map_info);
        if (!fds_is_exists(map_info.id, map_info.key)) {
            tag_emulation_factory_data(0, slotConfig.slots[0].tag_lf);
        }
    }

    if (slotConfig.slots[1].enabled_hf && slotConfig.slots[1].tag_hf == TAG_TYPE_MF0ICU1) {
        // Initialize a high -frequency M1 card in the card slot 2, if it does not exist.
        get_fds_map_by_slot_sense_type_for_dump(1, TAG_SENSE_HF, &map_info);
        if (!fds_is_exists(map_info.id, map_info.key)) {
            tag_emulation_factory_data(1, slotConfig.slots[1].tag_hf);
        }
    }

    if (slotConfig.slots[2].enabled_lf && slotConfig.slots[2].tag_lf == TAG_TYPE_EM410X) {
        // Initialize a low -frequency EM410X card in slot 3, if it does not exist.
        get_fds_map_by_slot_sense_type_for_dump(2, TAG_SENSE_LF, &map_info);
        if (!fds_is_exists(map_info.id, map_info.key)) {
            tag_emulation_factory_data(2, slotConfig.slots[2].tag_lf);
        }
    }
}
