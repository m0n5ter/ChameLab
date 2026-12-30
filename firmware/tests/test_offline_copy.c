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
#define ARRAY_SIZE(a) (sizeof(a) / sizeof((a)[0]))
#define PARADOX_DATA_SIZE 12
typedef struct { uint8_t unused; } protocol;
static const protocol em410x_64, em410x_electra, hidprox, ioprox, viking, pac, jablotron, idteck, indala, pyramid, paradox;
#define RGB_LIST_NUM 8
#define NRF_SUCCESS 0

typedef uint32_t ret_code_t;
#define LF_MAX_TAG_ID_SIZE 16
typedef struct { uint8_t uid[10]; } nfc_tag_14a_coll_res_entity_t;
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

static uint8_t card_data[16];
static unsigned notifications, hf_writes, lf_writes;
static bool fail_lf, fail_save;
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
static void device_state_slot_changed(uint8_t slot) {
    assert(slot == 0 && sensing && !reader_owns_pwm);
    notifications++;
}
static uint8_t get_device_mode(void) { return mode; }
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
static const uint8_t scan_data[16] = {
    0x12, 0x34, 0x56, 0x78, 0x90, 0xFF, 0x84, 0xA6, 0x4A, 0x98, 0xF8, 0xC8, 0x02, 0xAA, 0xBB, 0xCC
};

static bool mock_read(tag_specific_type_t type, uint8_t *out, size_t size) {
    assert(reader_owns_pwm && !sensing);
    if (!card_present || detected_type != type) return false;
    memcpy(out, scan_data, size);
    return true;
}

static bool em410x_read(uint8_t *out, uint32_t timeout) {
    assert(timeout == 150);
    lf_scans++;
    if (detected_type < TAG_TYPE_EM410X || detected_type > TAG_TYPE_EM410X_ELECTRA) return false;
    out[0] = detected_type >> 8;
    out[1] = detected_type;
    return mock_read(detected_type, out + 2, detected_type == TAG_TYPE_EM410X_ELECTRA ? 13 : 5);
}

static bool viking_read(uint8_t *out, uint32_t timeout) {
    assert(timeout == 100);
    return mock_read(TAG_TYPE_VIKING, out, 4);
}
static bool jablotron_read(uint8_t *out, uint32_t timeout) {
    assert(timeout == 120);
    return mock_read(TAG_TYPE_JABLOTRON, out, 5);
}
static bool hidprox_read(uint8_t *out, uint8_t format, uint32_t timeout) {
    assert(!format && timeout == 200);
    return mock_read(TAG_TYPE_HID_PROX, out, 16);
}
static bool ioprox_read(uint8_t *out, uint8_t format, uint32_t timeout) {
    assert(!format && timeout == 200);
    return mock_read(TAG_TYPE_IOPROX, out, 16);
}
static bool paradox_read(uint8_t *out, uint32_t timeout) {
    assert(timeout == 200);
    return mock_read(TAG_TYPE_PARADOX, out, 12);
}
static bool pyramid_read(uint8_t *out, uint32_t timeout) {
    assert(timeout == 200);
    return mock_read(TAG_TYPE_FARPOINTE_PYRAMID, out, 16);
}
static bool pac_read(uint8_t *out, uint32_t timeout) {
    assert(timeout == 500);
    return mock_read(TAG_TYPE_PAC, out, 8);
}
static bool idteck_read(uint8_t *out, uint32_t timeout) {
    assert(timeout == 160);
    return mock_read(TAG_TYPE_IDTECK, out, 8);
}
static bool indala_read(uint8_t *out, uint32_t timeout) {
    assert(timeout == 160);
    return mock_read(TAG_TYPE_INDALA, out, 8);
}

uint16_t lf_tag_id_size(tag_specific_type_t type);
static void tag_emulation_slot_set_enable(uint8_t slot, tag_sense_type_t sense, bool enabled) {
    assert(slot == 0 && enabled && (sense == TAG_SENSE_LF ? lf_writes : hf_writes));
}
static ret_code_t tag_emulation_append_lf(uint8_t slot, tag_specific_type_t type, const uint8_t *id) {
    assert(slot == 0 && saves == 1 && hf_scans == 1);
    if (fail_lf) return 1;
    types.tag_lf = type;
    memcpy(card_data, id, lf_tag_id_size(type));
    lf_writes++;
    return NRF_SUCCESS;
}
static void tag_emulation_restore_lf_sequence(void) {
    assert(!sensing);
    if (types.tag_lf != TAG_TYPE_UNDEFINED) {
        sequence_ready = true;
    }
}
static ret_code_t tag_emulation_save(void) {
    saves++;
    return fail_save ? 1 : NRF_SUCCESS;
}
static tag_specific_type_t scan_button_hf(nfc_tag_14a_coll_res_entity_t *identity) {
    assert(reader_owns_pwm && !sensing && lf_scans == 1);
    hf_scans++;
    identity->uid[0] = 0x12;
    return hf_present ? TAG_TYPE_NTAG_213 : TAG_TYPE_UNDEFINED;
}
static ret_code_t tag_emulation_append_hf(uint8_t slot, tag_specific_type_t type, const nfc_tag_14a_coll_res_entity_t *identity) {
    assert(slot == 0 && type == TAG_TYPE_NTAG_213 && identity->uid[0] == 0x12 && saves == 1);
    hf_writes++;
    types.tag_hf = type;
    return NRF_SUCCESS;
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
    notifications = hf_writes = lf_writes = 0;
    memset(card_data, 0, sizeof(card_data));

    btn_fn_copy_ic_uid();

    bool copied_lf = present && !fail_save && !fail_lf;
    bool copied_hf = hf && !fail_save;
    bool copied = copied_lf || copied_hf;
    bool emulating = copied || !start_in_reader;
    assert(mode == (emulating ? DEVICE_MODE_TAG : DEVICE_MODE_READER));
    assert(reader_owns_pwm == !emulating && sensing == emulating);
    assert(restarts == (emulating ? 1U : 0U));
    assert(hf_scans == 1);
    assert(lf_scans == 1);
    assert(saves == (unsigned)(present || hf) + copied);
    assert(notifications == copied && successes == copied && errors == !copied);
    assert(lf_writes == copied_lf && hf_writes == copied_hf);
    assert(types.tag_hf == (copied_hf ? TAG_TYPE_NTAG_213 : TAG_TYPE_MIFARE_1024));
    bool em_variant = detected >= TAG_TYPE_EM410X_16 && detected <= TAG_TYPE_EM410X_64;
    tag_specific_type_t expected = em_variant ? TAG_TYPE_EM410X : detected;
    assert(types.tag_lf == (copied_lf ? expected : lf_type));
    if (copied_lf) {
        uint16_t size = lf_tag_id_size(types.tag_lf);
        assert(size && memcmp(card_data, scan_data, size) == 0);
        if (detected == TAG_TYPE_EM410X_ELECTRA) assert(size == 13);
        if (detected == TAG_TYPE_HID_PROX) assert(size == 13 && card_data[13] == 0);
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
        TAG_TYPE_FARPOINTE_PYRAMID, TAG_TYPE_INDALA, TAG_TYPE_PARADOX};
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
    check_copy(false, true, false, TAG_TYPE_UNDEFINED, TAG_TYPE_EM410X_16);
    check_copy(false, true, true, TAG_TYPE_HID_PROX, TAG_TYPE_EM410X_32);
    check_copy(true, true, false, TAG_TYPE_EM410X, TAG_TYPE_EM410X_64);
    cases += 3;
    fail_lf = true;
    check_copy(true, true, true, TAG_TYPE_EM410X, TAG_TYPE_INDALA);
    fail_save = true;
    check_copy(false, true, true, TAG_TYPE_EM410X, TAG_TYPE_INDALA);
    printf("Offline copying scans both bands, selects new types and notifies once (%u cases).\n", cases);
    return 0;
}
