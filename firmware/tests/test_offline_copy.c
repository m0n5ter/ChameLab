#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "app_status.h"
#include "tag_base_type.h"
#include "wake_lock.h"

#define ALIGN_U32
#define NRF_LOG_INFO(...) ((void)0);
#define NRF_LOG_ERROR(...) ((void)0);
#define DEVICE_MODE_TAG 0
#define DEVICE_MODE_READER 1
#define PROJECT_CHAMELEON_ULTRA
#define rfid_state mode
#define LF_ANT_DRIVER 1
#define READER_POWER 2
#define HF_ANT_SEL 3
#define TAG_FIELD_LED_OFF() ((void)0)
#define BUTTON_1 1
#define BUTTON_2 2
#define SettingsButtonDisable 0
#define APP_TIMER_TICKS(ms) (ms)
#define LF_EM410X_TAG_ID_SIZE 5
#define LF_EM410X_ELECTRA_TAG_ID_SIZE 13
#define LF_IOPROX_TAG_ID_SIZE 16
#define LF_HIDPROX_TAG_ID_SIZE 13
#define LF_VIKING_TAG_ID_SIZE 4
#define LF_JABLOTRON_TAG_ID_SIZE 5
#define RGB_LIST_NUM 8
#define NRF_SUCCESS 0

typedef uint32_t ret_code_t;
typedef struct { uint8_t *buffer; uint16_t length; } tag_data_buffer_t;
typedef struct { uint16_t id, key; } fds_slot_record_map_t;
typedef uint32_t nrf_drv_gpiote_pin_t;

static bool m_system_off_processing, m_is_a_btn_press, m_is_b_btn_press;
static bool m_is_a_btn_release, m_is_b_btn_release, m_is_btn_long_press;
static wake_lock_t m_wake_lock;
static uint32_t m_last_btn_press, button_clock;
static uint8_t button_level, short_binding, long_binding;
static uint8_t settings_get_button_press_config(char button) {
    assert(button == 'a' || button == 'b');
    return short_binding;
}
static uint8_t settings_get_long_button_press_config(char button) {
    assert(button == 'a' || button == 'b');
    return long_binding;
}
static uint32_t settings_get_long_press_threshold(void) { return 1000; }
static uint32_t app_timer_cnt_get(void) { return button_clock; }
static uint32_t app_timer_cnt_diff_compute(uint32_t now, uint32_t before) { return now - before; }
static uint8_t nrf_gpio_pin_read(uint32_t pin) { (void)pin; return button_level; }

static uint8_t card_data[152];
static tag_data_buffer_t buffer = {card_data, sizeof(card_data)};
static tag_slot_specific_type_t types;
static uint8_t mode;
static bool reader_owns_pwm, sensing, card_present, hf_present;
static bool sequence_ready, m_is_field_on;
static unsigned lf_scans, hf_scans, restarts, saves, successes, errors;
static tag_specific_type_t detected_type;
static bool g_is_tag_emulating;
static uint8_t selected_slot;
static uint32_t led_pins[RGB_LIST_NUM];

static uint8_t tag_emulation_get_slot(void) { return 0; }
static void device_state_slot_changed(uint8_t slot) { assert(slot == 0); }
static uint8_t get_device_mode(void) { return mode; }
static void tag_emulation_get_specific_types_by_slot(uint8_t slot, tag_slot_specific_type_t *out) {
    assert(slot == 0);
    *out = types;
}
static tag_data_buffer_t *get_buffer_by_tag_type(tag_specific_type_t type) {
    return type == TAG_TYPE_UNDEFINED ? NULL : &buffer;
}
static void tag_emulation_sense_end(void) {
    sensing = false;
    sequence_ready = false;
}
static void tag_emulation_sense_run(void) {
    // LF reader and emulator both initialize PWM0: the real driver rejects the second owner.
    assert(!reader_owns_pwm);
    assert(types.tag_lf == TAG_TYPE_UNDEFINED || sequence_ready);
    sensing = true;
    restarts++;
}
static void reader_mode_enter(void) {
    tag_emulation_sense_end();
    reader_owns_pwm = true;
    mode = DEVICE_MODE_READER;
}
static void lf_125khz_radio_uninit(void) { reader_owns_pwm = false; }
static void pcd_14a_reader_uninit(void) { }
static void pcd_14a_reader_antenna_off(void) { }
static void hf14a_4_session_reset(bool send_deselect) { (void)send_deselect; }
static void nrf_gpio_cfg_output(uint32_t pin) { (void)pin; }
static void nrf_gpio_pin_set(uint32_t pin) { (void)pin; }
static void nrf_gpio_pin_clear(uint32_t pin) { (void)pin; }
static uint32_t *hw_get_led_array(void) { return led_pins; }
static void rgb_marquee_stop(void) { }
static uint8_t tag_emulation_slot_find_prev(uint8_t slot) { assert(slot == 0); return 7; }
static uint8_t tag_emulation_slot_find_next(uint8_t slot) { assert(slot == 0); return 1; }
static ret_code_t tag_emulation_save_data(void) { saves++; return NRF_SUCCESS; }
static ret_code_t tag_emulation_flush_slot_hf_cache(void) { return NRF_SUCCESS; }
static void tag_emulation_invalidate_slot_hf_cache(uint8_t slot) { assert(slot < 8); }
static void tag_emulation_set_slot(uint8_t slot) { selected_slot = slot; }
static void tag_emulation_load_data(void) { sequence_ready = true; }
static void apply_slot_change(uint8_t before, uint8_t after) {
    assert(before == 0 && after == selected_slot);
}
static void bsp_delay_ms(uint16_t ms) { (void)ms; }
static void bsp_wdt_feed(void) { assert(reader_owns_pwm && !sensing); }
static void offline_status_ok(void) { successes++; }
static void offline_status_error(void) { errors++; }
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
static uint16_t lf_tag_id_size(tag_specific_type_t type);
static uint8_t scan_lf_auto(uint8_t *out, uint16_t *length) {
    assert(reader_owns_pwm && !sensing);
    lf_scans++;
    *length = 0;
    if (!card_present) return STATUS_LF_TAG_NO_FOUND;
    out[0] = detected_type >> 8;
    out[1] = detected_type;
    *length = 2 + lf_tag_id_size(detected_type);
    memset(out + 2, 0x42, *length - 2);
    return STATUS_LF_TAG_OK;
}
static void tag_emulation_slot_set_enable(uint8_t slot, tag_sense_type_t sense, bool enabled) {
    assert(slot == 0 && sense == TAG_SENSE_LF && enabled);
}
static uint8_t scan_em410x(uint8_t *out) { return scan_lf(out, true); }
static uint8_t scan_viking(uint8_t *out) { return scan_lf(out, false); }
static uint8_t scan_jablotron(uint8_t *out) { return scan_lf(out, false); }
static uint8_t scan_pac(uint8_t *out) { return scan_lf(out, false); }
static uint8_t scan_idteck(uint8_t *out) { return scan_lf(out, false); }
static uint8_t scan_pyramid(uint8_t *out) { return scan_lf(out, false); }
static uint8_t scan_paradox(uint8_t *out) { return scan_lf(out, false); }
static uint8_t scan_hidprox(uint8_t *out, uint8_t format) {
    assert(format == 0);
    return scan_lf(out, false);
}
static uint8_t scan_ioprox(uint8_t *out, uint8_t format) {
    assert(format == 0);
    return scan_lf(out, false);
}
static uint16_t lf_tag_id_size(tag_specific_type_t type) {
    switch (type) {
        case TAG_TYPE_EM410X: return 5;
        case TAG_TYPE_EM410X_ELECTRA: return 13;
        case TAG_TYPE_HID_PROX: return 13;
        case TAG_TYPE_IOPROX: return 16;
        case TAG_TYPE_VIKING: return 4;
        case TAG_TYPE_JABLOTRON: return 5;
        case TAG_TYPE_PAC:
        case TAG_TYPE_IDTECK: return 8;
        case TAG_TYPE_FARPOINTE_PYRAMID: return 16;
        default: return 0;
    }
}
static void tag_emulation_change_type(uint8_t slot, tag_specific_type_t type) {
    assert(slot == 0);
    types.tag_lf = type;
}
static void tag_emulation_load_by_buffer(tag_specific_type_t type, bool crc) {
    assert(type == types.tag_lf && !crc && !sensing);
    sequence_ready = true;
}
static void tag_emulation_restore_lf_sequence(void) {
    assert(!sensing);
    if (types.tag_lf != TAG_TYPE_UNDEFINED) {
        sequence_ready = true;
    }
}
static ret_code_t tag_emulation_save(void) { saves++; return NRF_SUCCESS; }
static void get_fds_map_by_slot_sense_type_for_nick(uint8_t slot, tag_sense_type_t sense,
                                                  fds_slot_record_map_t *map) {
    assert(slot == 0 && sense == TAG_SENSE_LF);
    map->id = 1;
    map->key = 2;
}
static void fds_write_sync(uint16_t id, uint16_t key, size_t size, uint8_t *data) {
    assert(id == 1 && key == 2 && size == 36);
    assert(data[0] == 6 && memcmp(data + 1, "Cloned", 6) == 0);
}
static bool btn_fn_copy_hf(uint8_t slot, tag_specific_type_t type) {
    assert(slot == 0 && type == types.tag_hf);
    assert(reader_owns_pwm && !sensing);
    hf_scans++;
    return hf_present;
}

#include "offline_copy_under_test.c"

static void check_slot_cycle(bool start_in_reader, bool dec) {
    types.tag_lf = TAG_TYPE_EM410X;
    mode = start_in_reader ? DEVICE_MODE_READER : DEVICE_MODE_TAG;
    reader_owns_pwm = start_in_reader;
    sensing = !start_in_reader;
    sequence_ready = !start_in_reader;
    saves = restarts = 0;
    selected_slot = 0;

    cycle_slot(dec);

    assert(selected_slot == (dec ? 7 : 1));
    assert(mode == (start_in_reader ? DEVICE_MODE_READER : DEVICE_MODE_TAG));
    assert(reader_owns_pwm == start_in_reader && sensing == !start_in_reader);
    assert(saves == 1 && restarts == (start_in_reader ? 0U : 1U));
}

static void check_long_press(nrf_drv_gpiote_pin_t pin, bool short_enabled, bool long_enabled) {
    m_is_a_btn_press = m_is_b_btn_press = false;
    m_is_a_btn_release = m_is_b_btn_release = m_is_btn_long_press = false;
    short_binding = short_enabled ? 1 : SettingsButtonDisable;
    long_binding = long_enabled ? 3 : SettingsButtonDisable;
    button_clock = 100;
    button_level = 1;
    timer_button_event_handle(&pin);
    button_clock += 1500;
    button_level = 0;
    timer_button_event_handle(&pin);
    bool enabled = short_enabled || long_enabled;
    assert(m_is_btn_long_press == enabled);
    assert(m_is_a_btn_release == (enabled && pin == BUTTON_2));
    assert(m_is_b_btn_release == (enabled && pin == BUTTON_1));
}

static void check_copy(bool start_in_reader, bool present, bool hf, tag_specific_type_t lf_type,
                       tag_specific_type_t detected) {
    types.tag_lf = lf_type;
    types.tag_hf = TAG_TYPE_MIFARE_1024;
    mode = start_in_reader ? DEVICE_MODE_READER : DEVICE_MODE_TAG;
    reader_owns_pwm = start_in_reader;
    sensing = !start_in_reader;
    sequence_ready = !start_in_reader;
    card_present = present;
    hf_present = hf;
    detected_type = detected;
    lf_scans = hf_scans = restarts = saves = successes = errors = 0;
    memset(card_data, 0, sizeof(card_data));

    btn_fn_copy_ic_uid();

    bool copied_lf = present;
    bool emulating = copied_lf || hf || !start_in_reader;
    assert(mode == (emulating ? DEVICE_MODE_TAG : DEVICE_MODE_READER));
    assert(reader_owns_pwm == !emulating && sensing == emulating);
    assert(restarts == (emulating ? 1U : 0U));
    assert(hf_scans == 1);
    assert(lf_scans == 1);
    assert(saves == (copied_lf || hf ? 1U : 0U));
    assert(successes == saves && errors == (saves ? 0U : 1U));
    bool em410x = lf_type == TAG_TYPE_EM410X || lf_type == TAG_TYPE_EM410X_ELECTRA;
    assert(types.tag_lf == (copied_lf && (em410x || lf_type == TAG_TYPE_UNDEFINED) ? detected : lf_type));
    if (copied_lf) {
        uint16_t size = lf_tag_id_size(types.tag_lf);
        assert(card_data[0] == 0x42 && card_data[size - 1] == 0x42);
        assert(card_data[size] == 0); // Copying a single card clears the old cycle.
    }
}

int main(void) {
    for (unsigned reader = 0; reader < 2; reader++) {
        check_slot_cycle(reader, false);
        check_slot_cycle(reader, true);
    }
    puts("Slot buttons preserve reader ownership of PWM0 in both directions.");
    for (unsigned button = BUTTON_1; button <= BUTTON_2; button++) {
        for (unsigned short_enabled = 0; short_enabled < 2; short_enabled++) {
            for (unsigned long_enabled = 0; long_enabled < 2; long_enabled++) {
                check_long_press(button, short_enabled, long_enabled);
            }
        }
    }
    const tag_specific_type_t lf_types[] = {TAG_TYPE_UNDEFINED, TAG_TYPE_EM410X,
        TAG_TYPE_EM410X_ELECTRA, TAG_TYPE_HID_PROX, TAG_TYPE_IOPROX,
        TAG_TYPE_VIKING, TAG_TYPE_JABLOTRON, TAG_TYPE_PAC, TAG_TYPE_IDTECK,
        TAG_TYPE_FARPOINTE_PYRAMID};
    unsigned cases = 0;
    for (unsigned reader = 0; reader < 2; reader++) {
        for (unsigned present = 0; present < 2; present++) {
            for (unsigned hf = 0; hf < 2; hf++) {
                for (size_t i = 0; i < sizeof(lf_types) / sizeof(lf_types[0]); i++) {
                    check_copy(reader, present, hf, lf_types[i], TAG_TYPE_EM410X);
                    check_copy(reader, present, hf, lf_types[i], TAG_TYPE_EM410X_ELECTRA);
                    cases += 2;
                }
            }
        }
    }
    for (size_t i = 1; i < sizeof(lf_types) / sizeof(lf_types[0]); i++) {
        check_copy(false, true, false, TAG_TYPE_UNDEFINED, lf_types[i]);
        check_copy(true, true, false, TAG_TYPE_UNDEFINED, lf_types[i]);
        cases += 2;
    }
    printf("Offline copying initializes empty LF sides, preserves populated types and starts emulation (%u cases).\n", cases);
    return 0;
}
