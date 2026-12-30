#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "tag_base_type.h"

#define PROJECT_CHAMELEON_ULTRA
#define NRF_SUCCESS 0
#define NRF_ERROR_INVALID_STATE 8
#define DEVICE_MODE_NONE 0
#define DEVICE_MODE_TAG 1
#define DEVICE_MODE_READER 2
#define LF_ANT_DRIVER 1
#define READER_POWER 2
#define HF_ANT_SEL 3
#define LF_MOD 4
#define RGB_BLUE 1
#define RGB_GREEN 2
#define PROFILE_LF_ENTRY_SIZE 22
#define PROFILE_MODE_PER_FIELD 0
#define PROFILE_MODE_WHILE_PRESENT 1
#define PROFILE_MODE_MANUAL 2
#define LF_CYCLE_SIZE 184
#define LF_CYCLE_SIZE_V5 152
#define LF_CYCLE_COUNT 18
#define LF_CYCLE_MODE_WHILE_PRESENT 1
#define NRF_LPCOMP_EVENT_UP 1
#define NRF_LPCOMP_EVENT_READY 0
#define LPCOMP_INTENSET_UP_Msk 1u
#define NRFX_PWM_FLAG_STOP 1u
#define HF_CYCLE_FIELD_GAP_MS 250u
#define APP_TIMER_TICKS(ms) (ms)
#define ARRAY_SIZE(a) (sizeof(a) / sizeof((a)[0]))
#define CRITICAL_REGION_ENTER() ((void)0)
#define CRITICAL_REGION_EXIT() ((void)0)
#define NRF_LOG_INFO(...) ((void)0)
#define NRF_LOG_ERROR(...) ((void)0)
#define TAG_FIELD_LED_ON() do { field_led = true; } while (0);
#define TAG_FIELD_LED_OFF() do { field_led = false; } while (0);
#define ANT_NO_MOD() ((void)0)

typedef uint32_t ret_code_t;
typedef uint8_t device_mode_t;
typedef uint32_t nrf_lpcomp_event_t;
typedef struct { uint16_t length; uint8_t *buffer; uint16_t *crc; } tag_data_buffer_t;
typedef struct { uint16_t id; uint16_t key; } fds_slot_record_map_t;
typedef struct { uint8_t mode; uint8_t bursts; uint8_t silence; } lf_cycle_settings_t;
typedef struct { uint32_t id; } nrf_pwm_sequence_t;
typedef struct { uint32_t INTENSET; } lpcomp_reg_t;
typedef struct { uint8_t dummy; } nrfx_pwm_t;
typedef struct { uint8_t dummy; } app_timer_id_dummy_t;
typedef app_timer_id_dummy_t *app_timer_id_t;
typedef struct { const nrf_pwm_sequence_t *(*modulator)(void *, uint8_t *); } protocol;
typedef struct { tag_specific_type_t type; const protocol *proto; uint16_t id_size; } lf_tag_protocol_t;

typedef enum {
    HF_CYCLE_IDLE = 0,
    HF_CYCLE_DWELLING,
    HF_CYCLE_SILENCE,
    HF_CYCLE_TAP_DEBOUNCE,
} hf_cycle_phase_t;

static lpcomp_reg_t fake_lpcomp_reg;
#define NRF_LPCOMP (&fake_lpcomp_reg)
static const nrfx_pwm_t m_broadcast = {0};
static const nrf_pwm_sequence_t *m_pwm_seq = NULL;
static nrf_pwm_sequence_t modulated_seq;

static device_mode_t rfid_state = DEVICE_MODE_NONE;
static bool m_is_field_on = false;
static bool field_led = false;
static volatile bool g_is_tag_emulating = false;
static bool g_usb_led_marquee_enable = false;
static volatile bool m_is_lf_emulating = false;
static tag_specific_type_t m_tag_type = TAG_TYPE_UNDEFINED;
static bool m_profile_mode = false;
static uint8_t m_profile_slot = 0;
static uint16_t m_profile_count = 0;
static volatile uint16_t m_profile_index = 0;
static uint8_t m_profile_cur[PROFILE_LF_ENTRY_SIZE];
static uint8_t m_profile_next[PROFILE_LF_ENTRY_SIZE];
static volatile uint16_t m_profile_next_index = 0;
static volatile bool m_profile_next_ready = false;
static volatile bool m_profile_prefetch_needed = false;
static volatile bool m_profile_reload_needed = false;
static volatile bool m_profile_advance_on_lost = false;
static const uint8_t *m_cycle_record = NULL;
static uint8_t m_cycle_count = 1, m_cycle_index = 0;
static bool m_cycle_while_present = false;
static uint8_t m_cycle_bursts = 1, m_cycle_elapsed = 0;
static uint8_t m_cycle_gap_steps = 0;

static uint8_t m_tag_data_buffer_hf[64];
static uint16_t m_tag_data_hf_crc = 0;
static tag_data_buffer_t m_tag_data_hf = {sizeof(m_tag_data_buffer_hf), m_tag_data_buffer_hf, &m_tag_data_hf_crc};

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

static app_timer_id_dummy_t m_hf_cycle_timer_obj;
static app_timer_id_t m_hf_cycle_timer = &m_hf_cycle_timer_obj;
static bool m_hf_cycle_timer_created = true;
static bool hf_timer_running = false;
static uint32_t now_ticks;
static uint32_t hf_timer_ticks = 0;
static unsigned hf_timer_starts = 0;
static unsigned hf_timer_stops = 0;

static bool nfc_silent = false;
static bool sd_enabled = true;
static bool force_dirty_hf_save = false;
static bool mf1_detection = false;
static uint8_t active_slot = 0;
static tag_slot_specific_type_t active_types = {TAG_TYPE_MIFARE_1024, TAG_TYPE_EM410X};
static uint16_t lf_runtime_pos = 0;
static uint16_t hf_runtime_pos = 0;
static unsigned lf_buffer_loads = 0;
static unsigned pwm_playbacks = 0;
static uint32_t last_played_card_id = 0;
static uint8_t lf_entries[3][PROFILE_LF_ENTRY_SIZE];

static const nrf_pwm_sequence_t *fake_modulator(void *ctx, uint8_t *data) {
    (void)ctx;
    modulated_seq.id = ((uint32_t)data[0] << 24) | ((uint32_t)data[1] << 16) |
                       ((uint32_t)data[2] << 8) | data[3];
    return &modulated_seq;
}
static const protocol fake_proto = {fake_modulator};
static const lf_tag_protocol_t fake_lf_proto = {TAG_TYPE_EM410X, &fake_proto, 5};
static const lf_tag_protocol_t *lf_protocol(tag_specific_type_t type) {
    return type == TAG_TYPE_EM410X ? &fake_lf_proto : NULL;
}
static void lf_pwm_scale_sequence(tag_specific_type_t type, const nrf_pwm_sequence_t *seq, uint32_t freq_hz) {
    (void)type; (void)seq; (void)freq_hz;
}
static bool lf_modulate_profile_entry(const uint8_t entry[PROFILE_LF_ENTRY_SIZE]) {
    tag_specific_type_t type = (tag_specific_type_t)(((uint16_t)entry[0] << 8) | entry[1]);
    const lf_tag_protocol_t *p = lf_protocol(type);
    if (p == NULL) return false;
    m_tag_type = type;
    m_pwm_seq = p->proto->modulator(NULL, (uint8_t *)(entry + 2));
    return true;
}

static bool nrf_sdh_is_enabled(void) { return sd_enabled; }
static void hf14a_4_session_reset(bool d) { (void)d; }
static void pcd_14a_reader_antenna_off(void) { }
static void lf_125khz_radio_uninit(void) { }
static void pcd_14a_reader_uninit(void) { }
static void nrf_gpio_cfg_output(uint32_t p) { (void)p; }
static void nrf_gpio_pin_clear(uint32_t p) { (void)p; }
static void nrf_gpio_pin_set(uint32_t p) { (void)p; }
static void bsp_delay_ms(uint16_t ms) { (void)ms; }
static void tag_emulation_sense_run(void) { }
static void sleep_timer_stop(void) { }
static void sleep_timer_start(uint32_t ms) { (void)ms; }
static uint32_t settings_get_sleep_timeout(void) { return 8000; }
static void set_slot_light_color(uint8_t c) { (void)c; }
static void lpcomp_enable_safe(void) { }
static void lpcomp_disable_safe(void) { }
static void nrf_lpcomp_event_clear(nrf_lpcomp_event_t e) { (void)e; }
static void cycle_gap_stop(void) { }
static uint16_t playback_burst_frames(void) { return 30; }
static void lf_cycle_pos_get(uint8_t *s, uint8_t *i) { *s = 0; *i = 0; }
static void lf_cycle_pos_set(uint8_t s, uint8_t i) { (void)s; (void)i; }
static void cycle_select(uint8_t i) { (void)i; }
static uint32_t lf_cycle_freq(const uint8_t *d, uint16_t l, uint8_t i) { (void)d; (void)l; (void)i; return 125000; }
static bool lf_cycle_has_list(const uint8_t *d, uint16_t l) { (void)d; (void)l; return false; }
static bool lf_cycle_valid(const uint8_t *d, uint16_t l) { (void)d; (void)l; return false; }
static bool lf_cycle_has_custom_freqs(const uint8_t *d, uint16_t l) { (void)d; (void)l; return false; }
static lf_cycle_settings_t lf_cycle_settings(const uint8_t *d, uint16_t l) {
    (void)d; (void)l;
    return (lf_cycle_settings_t){0, 1, 0};
}
static void nrfx_pwm_simple_playback(const nrfx_pwm_t *p, const nrf_pwm_sequence_t *seq, uint16_t count, uint32_t flags) {
    (void)p; (void)count; (void)flags;
    assert(seq != NULL);
    pwm_playbacks++;
    last_played_card_id = seq->id;
}
static uint8_t tag_emulation_get_slot(void) { return active_slot; }
static void tag_emulation_get_specific_types_by_slot(uint8_t slot, tag_slot_specific_type_t *out) {
    assert(slot == active_slot);
    *out = active_types;
}
static bool tag_emulation_load_by_buffer(tag_specific_type_t type, bool update_crc) {
    (void)update_crc;
    if (type == TAG_TYPE_EM410X) {
        lf_buffer_loads++;
    }
    return true;
}
static void device_state_slot_changed(uint8_t slot) { (void)slot; }
static void device_state_active_changed(void) { }
static void nfc_tag_14a_set_silent(bool silent) { nfc_silent = silent; }
static bool hf_cycle_is_detection_paused(void) { return mf1_detection; }
static uint32_t app_timer_cnt_get(void) { return now_ticks; }
static uint32_t app_timer_cnt_diff_compute(uint32_t now, uint32_t then) {
    return (now - then) & 0xffffffu;
}
static void app_timer_start(app_timer_id_t t, uint32_t ticks, void *ctx) {
    (void)t; (void)ctx;
    hf_timer_running = true;
    hf_timer_ticks = ticks;
    hf_timer_starts++;
}
static void app_timer_stop(app_timer_id_t t) {
    (void)t;
    hf_timer_running = false;
    hf_timer_stops++;
}
static void profile_runtime_pos_set(tag_sense_type_t sense, uint8_t slot, uint16_t index) {
    assert(slot == active_slot);
    if (sense == TAG_SENSE_LF) lf_runtime_pos = index;
    else if (sense == TAG_SENSE_HF) hf_runtime_pos = index;
}
static uint16_t profile_runtime_pos_get(tag_sense_type_t sense, uint8_t slot, uint16_t count, uint16_t fallback) {
    (void)slot; (void)count; (void)fallback;
    return sense == TAG_SENSE_LF ? lf_runtime_pos : hf_runtime_pos;
}
static bool profile_lf_entry(uint8_t slot, uint16_t index, uint8_t entry[PROFILE_LF_ENTRY_SIZE]) {
    if (slot != active_slot || index >= 3) return false;
    memcpy(entry, lf_entries[index], PROFILE_LF_ENTRY_SIZE);
    return true;
}
static tag_specific_type_t profile_resolve_index(uint8_t slot, tag_sense_type_t sense, uint16_t index,
                                                 tag_specific_type_t fallback, uint16_t *key) {
    (void)fallback;
    assert(slot == active_slot && sense == TAG_SENSE_HF && index < 3);
    *key = (uint16_t)(0x10 + index);
    return TAG_TYPE_MIFARE_1024;
}
static void get_fds_map_by_slot_sense_type_for_dump(uint8_t slot, tag_sense_type_t sense, fds_slot_record_map_t *map) {
    map->id = (uint16_t)(0x1100 + slot);
    map->key = sense == TAG_SENSE_HF ? 2 : 1;
}
static bool hf_storage_read(uint16_t id, uint16_t key, tag_specific_type_t type, uint16_t *len, uint8_t *buf) {
    (void)id; (void)type;
    buf[0] = (uint8_t)key;
    *len = 16;
    return true;
}
static ret_code_t save_data_by_tag_type(uint8_t slot, tag_specific_type_t type) {
    (void)slot; (void)type;
    if (force_dirty_hf_save && !nrf_sdh_is_enabled()) {
        return NRF_ERROR_INVALID_STATE;
    }
    return NRF_SUCCESS;
}

static void apply_hf_settings(uint8_t slot, tag_specific_type_t type, uint8_t *buffer) {
    (void)slot;
    (void)type;
    (void)buffer;
}

#include "field_wake_cycle_under_test.c"

static void make_lf_entry(uint8_t idx, uint8_t tag_byte) {
    memset(lf_entries[idx], 0, PROFILE_LF_ENTRY_SIZE);
    lf_entries[idx][0] = (uint8_t)(TAG_TYPE_EM410X >> 8);
    lf_entries[idx][1] = (uint8_t)(TAG_TYPE_EM410X & 0xFF);
    lf_entries[idx][2] = tag_byte;
    lf_entries[idx][3] = 0x11;
    lf_entries[idx][4] = 0x22;
    lf_entries[idx][5] = idx;
    lf_entries[idx][18] = 0x00;
    lf_entries[idx][19] = 0x01;
    lf_entries[idx][20] = 0xE8;
    lf_entries[idx][21] = 0x48;
}

static void test_lf_native_profile_survives_wakeup_and_reader_mode(void) {
    make_lf_entry(0, 0xAA);
    make_lf_entry(1, 0xBB);
    make_lf_entry(2, 0xCC);
    active_slot = 0;
    active_types.tag_lf = TAG_TYPE_EM410X;
    rfid_state = DEVICE_MODE_NONE;
    lf_runtime_pos = 0;
    lf_buffer_loads = 0;
    pwm_playbacks = 0;

    // 1. Boot: tag_emulation_init() loads native LF profile list, then tag_mode_enter() runs.
    assert(lf_tag_load_profile_list(0, 3, 0, PROFILE_MODE_PER_FIELD, 1, 0));
    tag_mode_enter();
    assert(lf_buffer_loads == 0);
    assert(m_profile_mode && m_profile_count == 3 && m_profile_index == 0);
    assert(lf_tag_has_pwm_seq());

    // 2. Wake from LF field: card 0 plays and runtime position advances to card 1 for next wake.
    lpcomp_event_handler(NRF_LPCOMP_EVENT_UP);
    assert(pwm_playbacks == 1);
    assert(last_played_card_id == 0xAA112200u);
    assert(lf_runtime_pos == 1);

    // 3. Field lost: prefetched card 1 becomes active immediately; process prefetches card 2.
    lf_field_lost();
    assert(m_profile_index == 1);
    assert(m_profile_prefetch_needed);
    lf_tag_profile_process();
    assert(m_profile_next_ready && m_profile_next_index == 2);

    // 4. Reader mode round-trip clears m_pwm_seq: tag_mode_enter() must restore card 1 without wiping profile mode.
    rfid_state = DEVICE_MODE_READER;
    m_pwm_seq = NULL;
    tag_mode_enter();
    assert(lf_buffer_loads == 0);
    assert(m_profile_mode && m_profile_count == 3 && m_profile_index == 1);
    assert(lf_tag_has_pwm_seq());

    // 5. Next tap plays card 1 and advances to card 2.
    lpcomp_event_handler(NRF_LPCOMP_EVENT_UP);
    assert(pwm_playbacks == 2);
    assert(last_played_card_id == 0xBB112201u);
    assert(lf_runtime_pos == 2);
    lf_field_lost();
    assert(m_profile_index == 2);
}

static void init_hf_cycle(uint8_t mode) {
    memset(&m_hf_cycle, 0, sizeof(m_hf_cycle));
    m_hf_cycle.active = true;
    m_hf_cycle.slot = 0;
    m_hf_cycle.count = 3;
    m_hf_cycle.mode = mode;
    m_hf_cycle.index = 0;
    m_hf_cycle.loaded_key = 0x10;
    m_hf_cycle.loaded_type = TAG_TYPE_MIFARE_1024;
    hf_runtime_pos = 0;
    hf_timer_running = false;
    hf_timer_starts = 0;
    hf_timer_stops = 0;
    nfc_silent = false;
    sd_enabled = true;
    force_dirty_hf_save = false;
    mf1_detection = false;
    now_ticks = 0;
}

static void test_hf_each_tap_switches_during_wakeup_before_main_loop(void) {
    init_hf_cycle(PROFILE_MODE_PER_FIELD);

    // 1. Tap 1 arrives and ends before tag_emulation_cycle_process() ever runs.
    tag_emulation_on_hf_field_detected();
    tag_emulation_on_hf_frame_activity();
    tag_emulation_on_hf_field_lost();
    assert(m_hf_cycle.phase == HF_CYCLE_TAP_DEBOUNCE);
    assert(hf_timer_running && hf_timer_ticks == HF_CYCLE_FIELD_GAP_MS);

    // 2. Brief RF dropout (<250 ms) cancels debounce and preserves activity.
    tag_emulation_on_hf_field_detected();
    assert(m_hf_cycle.phase == HF_CYCLE_IDLE);
    assert(!hf_timer_running);
    assert(m_hf_cycle.field_saw_activity);
    tag_emulation_on_hf_field_lost();
    assert(m_hf_cycle.phase == HF_CYCLE_TAP_DEBOUNCE && hf_timer_running);

    // 3. Debounce timer expires while main() is still busy: switch commits immediately and silences old card.
    hf_timer_running = false;
    hf_cycle_timer_handler(NULL);
    assert(m_hf_cycle.tap_switch_pending && m_hf_cycle.tap_switch_target == 1);
    assert(hf_runtime_pos == 1);
    assert(nfc_silent);
    uint16_t reported_idx = 0;
    bool reported_emu = false;
    tag_emulation_get_hf_profile_pos(0, 3, PROFILE_MODE_PER_FIELD, 0, &reported_idx, &reported_emu);
    assert(reported_idx == 1);

    // 4. Tap 2 arrives right after debounce before main loop runs: switch is NOT cancelled, old card stays silent.
    tag_emulation_on_hf_field_detected();
    assert(m_hf_cycle.tap_switch_pending && m_hf_cycle.tap_switch_target == 1);
    assert(nfc_silent);

    // 5. Cycle process runs (e.g. during lfclk_wait / animation slice): card 1 loads and un-silences.
    tag_emulation_cycle_process();
    assert(!m_hf_cycle.tap_switch_pending);
    assert(m_hf_cycle.index == 1 && m_hf_cycle.loaded_key == 0x11);
    assert(!nfc_silent);

    // 6. Dirty HF card before SoftDevice enabled defers flash write safely until SD enables.
    sd_enabled = false;
    force_dirty_hf_save = true;
    tag_emulation_on_hf_frame_activity();
    tag_emulation_on_hf_field_lost();
    hf_timer_running = false;
    hf_cycle_timer_handler(NULL);
    assert(m_hf_cycle.tap_switch_pending && m_hf_cycle.tap_switch_target == 2);
    tag_emulation_cycle_process();
    assert(m_hf_cycle.tap_switch_pending);
    assert(m_hf_cycle.index == 1);
    assert(nfc_silent);

    sd_enabled = true;
    tag_emulation_cycle_process();
    assert(!m_hf_cycle.tap_switch_pending);
    assert(m_hf_cycle.index == 2 && m_hf_cycle.loaded_key == 0x12);
    assert(!nfc_silent);
}

static void test_hf_in_field_keeps_deadline_between_polls(void) {
    init_hf_cycle(PROFILE_MODE_WHILE_PRESENT);
    m_hf_cycle.dwell_steps = 5;
    m_hf_cycle.silence_steps = 2;
    tag_emulation_on_hf_field_detected();
    assert(hf_timer_running && hf_timer_ticks == 500);
    for (unsigned poll = 0; poll < 4; ++poll) {
        tag_emulation_on_hf_frame_activity();
        now_ticks += 90;
        tag_emulation_on_hf_field_lost();
        now_ticks += 10;
        tag_emulation_on_hf_field_detected();
        tag_emulation_cycle_process();
        assert(hf_timer_starts == 1 && m_hf_cycle.index == 0);
    }

    // The dwell expires while the reader is between polls.
    now_ticks = 495;
    tag_emulation_on_hf_field_lost();
    now_ticks = 500;
    hf_timer_running = false;
    hf_cycle_timer_handler(NULL);
    tag_emulation_cycle_process();
    assert(m_hf_cycle.index == 0 && m_hf_cycle.timer_expired);
    now_ticks = 505;
    tag_emulation_on_hf_field_detected();
    tag_emulation_cycle_process();
    assert(m_hf_cycle.index == 1 && hf_runtime_pos == 1);
    assert(nfc_silent && hf_timer_running && hf_timer_ticks == 200);

    now_ticks = 600;
    tag_emulation_on_hf_field_lost();
    now_ticks = 610;
    tag_emulation_on_hf_field_detected();
    assert(nfc_silent && hf_timer_starts == 2);
    now_ticks = 705;
    hf_timer_running = false;
    hf_cycle_timer_handler(NULL);
    tag_emulation_cycle_process();
    assert(!nfc_silent && hf_timer_ticks == 500 && hf_timer_starts == 3);

    // A new session discards the old expiry and starts a full dwell.
    now_ticks = 1190;
    tag_emulation_on_hf_field_lost();
    now_ticks = 1205;
    hf_timer_running = false;
    hf_cycle_timer_handler(NULL);
    now_ticks = 1190 + HF_CYCLE_FIELD_GAP_MS;
    tag_emulation_on_hf_field_detected();
    tag_emulation_cycle_process();
    assert(m_hf_cycle.index == 1 && hf_timer_starts == 4 && hf_timer_ticks == 500);
}

int main(void) {
    test_lf_native_profile_survives_wakeup_and_reader_mode();
    test_hf_each_tap_switches_during_wakeup_before_main_loop();
    test_hf_in_field_keeps_deadline_between_polls();
    puts("Field wake-up LF and HF card switching tests passed.");
    return 0;
}
