#include "lf_tag_em.h"

#include <stdint.h>
#include <string.h>

#include "app_timer.h"
#include "app_util_platform.h"
#include "bsp_delay.h"
#include "device_state.h"
#include "fds_util.h"
#include "profile_store.h"
#include "nrf_drv_clock.h"
#include "nrf_gpio.h"
#include "nrf_sdh.h"
#include "nrf_soc.h"
#include "nrfx_lpcomp.h"
#include "nrfx_pwm.h"
#include "protocols/em410x.h"
#include "protocols/hidprox.h"
#include "protocols/idteck.h"
#include "protocols/indala.h"
#include "protocols/ioprox.h"
#include "protocols/jablotron.h"
#include "protocols/pac.h"
#include "protocols/pyramid.h"
#include "protocols/paradox.h"
#include "protocols/viking.h"
#include "syssleep.h"
#include "settings.h"
#include "tag_emulation.h"
#include "tag_persistence.h"

#define NRF_LOG_MODULE_NAME tag_em410x
#include "nrf_log.h"
#include "nrf_log_ctrl.h"
#include "nrf_log_default_backends.h"
NRF_LOG_MODULE_REGISTER();

#define ANT_NO_MOD() nrf_gpio_pin_clear(LF_MOD)

// Whether the USB light effect is allowed to enable
extern bool g_usb_led_marquee_enable;

// Whether it is currently in the low -frequency card number of broadcasting
static volatile bool m_is_lf_emulating = false;
// Track LPCOMP power state so nrfx_lpcomp_enable/disable are never called out of state
static bool m_lpcomp_enabled = false;
// Cache tag type
static tag_specific_type_t m_tag_type = TAG_TYPE_UNDEFINED;

static void lpcomp_enable_safe(void) {
    if (!m_lpcomp_enabled) {
        nrfx_lpcomp_enable();
        m_lpcomp_enabled = true;
    }
}

static void lpcomp_disable_safe(void) {
    if (m_lpcomp_enabled) {
        nrfx_lpcomp_disable();
        m_lpcomp_enabled = false;
    }
}

// The pwm to broadcast modulated card id
const nrfx_pwm_t m_broadcast = NRFX_PWM_INSTANCE(0);
const nrf_pwm_sequence_t *m_pwm_seq = NULL;

typedef struct {
    tag_specific_type_t type;
    const protocol *proto;
    uint16_t id_size;
} lf_tag_protocol_t;

// The emulated LF types. Their modulators don't use a codec, so they are called with NULL.
static const lf_tag_protocol_t m_lf_protocols[] = {
    {TAG_TYPE_EM410X,            &em410x_64,      LF_EM410X_TAG_ID_SIZE},
    {TAG_TYPE_EM410X_ELECTRA,    &em410x_electra, LF_EM410X_ELECTRA_TAG_ID_SIZE},
    {TAG_TYPE_HID_PROX,          &hidprox,        LF_HIDPROX_TAG_ID_SIZE},
    {TAG_TYPE_IOPROX,            &ioprox,         LF_IOPROX_TAG_ID_SIZE},
    {TAG_TYPE_VIKING,            &viking,         LF_VIKING_TAG_ID_SIZE},
    {TAG_TYPE_PAC,               &pac,            LF_PAC_TAG_ID_SIZE},
    {TAG_TYPE_JABLOTRON,         &jablotron,      LF_JABLOTRON_TAG_ID_SIZE},
    {TAG_TYPE_IDTECK,            &idteck,         LF_IDTECK_TAG_ID_SIZE},
    {TAG_TYPE_INDALA,            &indala,         LF_INDALA_TAG_ID_SIZE},
    {TAG_TYPE_FARPOINTE_PYRAMID, &pyramid,        LF_PYRAMID_TAG_ID_SIZE},
    {TAG_TYPE_PARADOX,           &paradox,        LF_PARADOX_TAG_ID_SIZE},
};

static const lf_tag_protocol_t *lf_protocol(tag_specific_type_t type) {
    for (uint8_t i = 0; i < ARRAY_SIZE(m_lf_protocols); i++) {
        if (m_lf_protocols[i].type == type) return &m_lf_protocols[i];
    }
    return NULL;
}

uint16_t lf_tag_id_size(tag_specific_type_t type) {
    const lf_tag_protocol_t *p = lf_protocol(type);
    return p ? p->id_size : 0;
}

// The loaded LF buffer while it holds a cycle; the interrupts read the cards from it.
static const uint8_t *m_cycle_record = NULL;
static uint8_t m_cycle_count = 1, m_cycle_index = 0;
// While-present mode: m_cycle_bursts bursts per card, m_cycle_gap_steps x 100 ms of silence
// between cards. False: the next card on each field appearance.
static bool m_cycle_while_present = false;
static uint8_t m_cycle_bursts = 1, m_cycle_elapsed = 0;
static uint8_t m_cycle_gap_steps = 0;
static volatile bool m_gap_active = false;
static bool m_gap_timer_created = false;
APP_TIMER_DEF(m_cycle_gap_timer);

// Unlimited native LF profile cycling (profile_store key 4): double-buffered 22-byte
// entries so ISRs never touch FDS while supporting arbitrarily large LF lists.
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

static uint16_t playback_burst_frames(void) {
    if (m_cycle_while_present) {
        return 10;
    }
    return 30;
}

// Cycle position persists across sleep in retention register GPREGRET(0): the LF field wakes
// the chip from System OFF through a reset, so RAM cannot carry it. Bits 1-3 hold the slot the
// position belongs to, so switching slots restarts at the first card; bits 4-6 hold the card
// index to start from at the next field appearance: the next card in the per-field mode, the
// card being sent when the field went away in the while-present mode. Bit 0 is the
// bootloader's DFU-enter flag and must stay clear. Power-on reset clears the register, so a
// battery pull also restarts at the first card.
#define LF_POS_SLOT_Pos 1
#define LF_POS_SLOT_Msk (7UL << LF_POS_SLOT_Pos)
#define LF_POS_INDEX_Pos 4
#define LF_POS_INDEX_Msk (7UL << LF_POS_INDEX_Pos)

static void lf_cycle_pos_get(uint8_t *slot, uint8_t *index) {
    uint32_t v = 0;
    if (nrf_sdh_is_enabled()) {
        sd_power_gpregret_get(0, &v);
    } else {
        v = NRF_POWER->GPREGRET;
    }
    *slot = (v & LF_POS_SLOT_Msk) >> LF_POS_SLOT_Pos;
    *index = (v & LF_POS_INDEX_Msk) >> LF_POS_INDEX_Pos;
}

void lf_tag_get_cycle_pos(uint8_t slot, uint8_t count, uint8_t *index_out, bool *emulating_out) {
    bool emulating = m_is_lf_emulating;
    uint8_t index = 0;
    if (count > 1) {
        if (emulating) {
            index = m_cycle_index < count ? m_cycle_index : 0;
        } else {
            uint8_t stored_slot = 0, stored_index = 0;
            lf_cycle_pos_get(&stored_slot, &stored_index);
            if (stored_slot == slot && stored_index < count) {
                index = stored_index;
            }
        }
    }
    *index_out = index;
    *emulating_out = emulating;
}

static void lf_cycle_pos_set(uint8_t slot, uint8_t index) {
    uint32_t mask = LF_POS_SLOT_Msk | LF_POS_INDEX_Msk;
    uint32_t val = (((uint32_t)slot << LF_POS_SLOT_Pos) & LF_POS_SLOT_Msk) |
                   (((uint32_t)index << LF_POS_INDEX_Pos) & LF_POS_INDEX_Msk);
    if (nrf_sdh_is_enabled()) {
        sd_power_gpregret_clr(0, mask);
        sd_power_gpregret_set(0, val);
    } else {
        NRF_POWER->GPREGRET = (NRF_POWER->GPREGRET & ~mask) | val;
    }
}

static tag_specific_type_t lf_cycle_entry_type(const uint8_t *data, uint8_t index) {
    const uint8_t *entry = data + LF_CYCLE_EXTRAS + (index - 1) * LF_CYCLE_ENTRY_SIZE;
    return (tag_specific_type_t)((entry[0] << 8) | entry[1]);
}

/**
 * @brief Scales a freshly modulated nominal-125kHz PWM waveform in-place to the
 * 16 MHz PWM base clock and `freq_hz` carrier frequency using a phase-error
 * accumulator so bit-boundary drift stays under 1 tick across the entire frame.
 */
static void lf_pwm_scale_sequence(tag_specific_type_t type, const nrf_pwm_sequence_t *seq, uint32_t freq_hz) {
    if (seq == NULL || seq->values.p_wave_form == NULL || seq->length < 4) return;
    freq_hz = lf_freq_normalize(freq_hz);
    uint64_t num_per_tick = IS_PSK1_TYPE(type) ? 2000000ULL : 16000000ULL;
    nrf_pwm_values_wave_form_t *vals = (nrf_pwm_values_wave_form_t *)seq->values.p_wave_form;
    size_t count = seq->length / 4;
    uint64_t acc = freq_hz / 2;
    for (size_t i = 0; i < count; i++) {
        uint16_t old_top = vals[i].counter_top;
        if (old_top == 0) continue;
        uint16_t ch0 = vals[i].channel_0;
        uint16_t pol = ch0 & (1U << 15);
        uint16_t cmp = ch0 & 0x7FFFU;

        uint64_t total = acc + (uint64_t)old_top * num_per_tick;
        uint16_t new_top = (uint16_t)(total / freq_hz);
        acc = total % freq_hz;

        uint16_t new_cmp;
        if (cmp == 0) {
            new_cmp = 0;
        } else if (cmp > old_top) {
            new_cmp = new_top + 1;
        } else {
            new_cmp = (uint16_t)(((uint32_t)cmp * new_top + old_top / 2) / old_top);
        }
        vals[i].counter_top = new_top;
        vals[i].channel_0 = pol | new_cmp;
    }
}

/**
 * @brief Makes card `index` of the cycle the one to send: builds its waveform and scales it to its frequency.
 * Waveforms are built in their protocol's buffer, shared by the cards of that protocol, so call
 * only while PWM is stopped (EasyDMA no longer reads the previous card's waveform).
 */
static void cycle_select(uint8_t index) {
    tag_specific_type_t type = index == 0 ? m_tag_type : lf_cycle_entry_type(m_cycle_record, index);
    const uint8_t *data = index == 0 ? m_cycle_record : m_cycle_record + LF_CYCLE_EXTRAS + (index - 1) * LF_CYCLE_ENTRY_SIZE + 2;
    uint32_t freq_hz = lf_cycle_freq(m_cycle_record, LF_CYCLE_SIZE, index);
    m_cycle_index = index;
    m_pwm_seq = lf_protocol(type)->proto->modulator(NULL, (uint8_t *)data);
    lf_pwm_scale_sequence(type, m_pwm_seq, freq_hz);
}

static bool lf_modulate_profile_entry(const uint8_t entry[PROFILE_LF_ENTRY_SIZE]) {
    tag_specific_type_t type = (tag_specific_type_t)(((uint16_t)entry[0] << 8) | entry[1]);
    const lf_tag_protocol_t *p = lf_protocol(type);
    if (p == NULL) return false;
    uint32_t freq_hz = ((uint32_t)entry[18] << 24) | ((uint32_t)entry[19] << 16) |
                       ((uint32_t)entry[20] << 8) | entry[21];
    m_tag_type = type;
    m_pwm_seq = p->proto->modulator(NULL, (uint8_t *)(entry + 2));
    lf_pwm_scale_sequence(type, m_pwm_seq, freq_hz);
    return true;
}

static void cycle_gap_stop(void) {
    if (m_gap_active) ANT_NO_MOD();  // release the antenna short held during the gap
    m_gap_active = false;
    if (m_gap_timer_created) APP_ERROR_CHECK(app_timer_stop(m_cycle_gap_timer));
}

// While-present mode: makes the next card current and remembers it, so a later field
// appearance resumes from it. Call only while PWM is stopped (see cycle_select).
static void cycle_advance(void) {
    if (m_profile_mode) {
        if (!m_profile_next_ready) return;
        memcpy(m_profile_cur, m_profile_next, sizeof(m_profile_cur));
        m_profile_index = m_profile_next_index;
        m_profile_next_ready = false;
        m_profile_prefetch_needed = true;
        lf_modulate_profile_entry(m_profile_cur);
        profile_runtime_pos_set(TAG_SENSE_LF, m_profile_slot, m_profile_index);
        device_state_slot_changed(m_profile_slot);
        return;
    }
    uint8_t next = (m_cycle_index + 1) % m_cycle_count;
    cycle_select(next);
    lf_cycle_pos_set(tag_emulation_get_slot(), next);
    device_state_active_changed();
}

static void lf_field_lost(void) {
    cycle_gap_stop();
    if (m_profile_mode && m_profile_advance_on_lost) {
        m_profile_advance_on_lost = false;
        uint16_t next = (uint16_t)((m_profile_index + 1u) % m_profile_count);
        if (m_profile_next_ready && m_profile_next_index == next) {
            memcpy(m_profile_cur, m_profile_next, sizeof(m_profile_cur));
            m_profile_index = next;
            m_profile_next_ready = false;
            m_profile_prefetch_needed = true;
            lf_modulate_profile_entry(m_profile_cur);
        } else {
            m_profile_index = next;
            m_profile_next_ready = false;
            m_profile_reload_needed = true;
        }
        device_state_slot_changed(m_profile_slot);
    } else if (m_cycle_count > 1 && !m_cycle_while_present) {
        // The retained next card becomes the reported position when emulation ends.
        device_state_active_changed();
    }
    // Open the incident interruption, so that the next event can be in and out normally
    g_is_tag_emulating = false;  // Reset the flag in the emulation
    m_is_lf_emulating = false;
    TAG_FIELD_LED_OFF()  // Make sure the indicator light of the LF field status
    // Re-arm LPCOMP so the next field appearance triggers lpcomp_event_handler.
    lpcomp_enable_safe();
    nrf_lpcomp_event_clear(NRF_LPCOMP_EVENT_UP);
    NRF_LPCOMP->INTENSET = LPCOMP_INTENSET_UP_Msk;
    // call sleep_timer_start *after* unsetting g_is_tag_emulating
    sleep_timer_start(settings_get_sleep_timeout());  // Start the timer to enter the sleep
    NRF_LOG_INFO("LF FIELD LOST");
}

/**
 * @brief Judge field status
 */
bool is_lf_field_exists(void) {
    bool was_enabled = m_lpcomp_enabled;
    if (!was_enabled) {
        lpcomp_enable_safe();
    }
    bsp_delay_us(30);  // Display for a period of time and sampling to avoid misjudgment
    nrf_lpcomp_task_trigger(NRF_LPCOMP_TASK_SAMPLE);
    bool exists = nrf_lpcomp_result_get() == 1;  // Determine the sampling results of the LF field status
    if (m_is_lf_emulating && exists) {
        lpcomp_disable_safe();
    }
    return exists;
}

/**
 * @brief LPCOMP event handler is called when LPCOMP detects voltage drop.
 *
 * This function is called from interrupt context so it is very important
 * to return quickly. Don't put busy loops or any other CPU intensive actions here.
 * It is also not allowed to call soft device functions from it (if LPCOMP IRQ
 * priority is set to APP_IRQ_PRIORITY_HIGH).
 */
static void lpcomp_event_handler(nrf_lpcomp_event_t event) {
    // Only when the lf-frequency emulation is not launched, and the analog card is started
    if (m_is_lf_emulating || event != NRF_LPCOMP_EVENT_UP) {
        return;
    }
    // No tag data loaded yet (a new slot before its default data is written)
    if (m_pwm_seq == NULL) {
        return;
    }

    sleep_timer_stop();  // turn off dormant delay
    // Disable LPCOMP during emulation - LF_RSSI fluctuates during load
    // modulation and would trigger spurious DOWN events with DETECT_CROSS.
    // Field-loss is checked periodically via EVT_END_SEQ0 in pwm_handler.
    lpcomp_disable_safe();

    // set the emulation status logo bit
    m_is_lf_emulating = true;
    g_is_tag_emulating = true;
    // turn off USB light effect when emulating cards
    g_usb_led_marquee_enable = false;

    // LED status update
    set_slot_light_color(RGB_BLUE);
    TAG_FIELD_LED_ON()

    // Per field: each field appearance emulates the next card of the cycle, so a reader reads
    // one steady card per presentation (the cleanest "card present" transition) and advancing
    // is a fresh tap. While present: start from the card that was being sent when the field
    // went away, then move on every m_cycle_bursts bursts. The position is kept in GPREGRET
    // across the reset that an LF-field wake causes.
    m_cycle_elapsed = 0;
    if (m_profile_mode) {
        uint16_t cur = m_profile_index;
        profile_runtime_pos_set(TAG_SENSE_LF, m_profile_slot,
            m_cycle_while_present ? cur : (uint16_t)((cur + 1u) % m_profile_count));
        m_profile_advance_on_lost = !m_cycle_while_present;
    } else if (m_cycle_count > 1) {
        uint8_t slot = tag_emulation_get_slot(), index;
        uint8_t stored_slot;
        lf_cycle_pos_get(&stored_slot, &index);
        if (stored_slot != slot || index >= m_cycle_count) index = 0;
        cycle_select(index);
        lf_cycle_pos_set(slot, m_cycle_while_present ? index : (index + 1) % m_cycle_count);
    } else {
        // Single card: m_pwm_seq is already the slot's own card. Still record the slot, so a
        // later return to a cycle slot restarts at its first card.
        lf_cycle_pos_set(tag_emulation_get_slot(), 0);
    }
    // Play a finite burst then stop - field check happens in EVT_STOPPED after
    // PWM has fully released LF_MOD, so ANT_NO_MOD() and the settle delay are
    // effective. NRFX_PWM_FLAG_LOOP kept the pin owned by the peripheral,
    // making the field check always read "present" due to self-drive on LF_RSSI.
    nrfx_pwm_simple_playback(&m_broadcast, m_pwm_seq, playback_burst_frames(), NRFX_PWM_FLAG_STOP);

    NRF_LOG_INFO("LF FIELD DETECTED");
}

static void lpcomp_init(void) {
    nrfx_lpcomp_config_t cfg = NRFX_LPCOMP_DEFAULT_CONFIG;
    cfg.input = LF_RSSI;
    cfg.hal.reference = NRF_LPCOMP_REF_SUPPLY_1_16;
    cfg.hal.detection = NRF_LPCOMP_DETECT_UP;
    cfg.hal.hyst = NRF_LPCOMP_HYST_50mV;

    ret_code_t err_code = nrfx_lpcomp_init(&cfg, lpcomp_event_handler);
    APP_ERROR_CHECK(err_code);
    m_lpcomp_enabled = false;
}

static void cycle_gap_tick(void *context) {
    (void)context;
    if (!m_gap_active || !m_is_lf_emulating) return;
    // Silence is over: un-short the antenna so it is resonant again, let the
    // peak detector settle and only then look at the reader field.
    m_gap_active = false;
    ANT_NO_MOD();
    bsp_delay_ms(2);
    if (!is_lf_field_exists()) {
        // The card before the gap stays the one to resume from.
        lf_field_lost();
        return;
    }
    lpcomp_disable_safe();
    cycle_advance();
    TAG_FIELD_LED_ON()
    nrfx_pwm_simple_playback(&m_broadcast, m_pwm_seq, playback_burst_frames(), NRFX_PWM_FLAG_STOP);
}

static void pwm_handler(nrfx_pwm_evt_type_t event_type) {
    if (event_type != NRFX_PWM_EVT_STOPPED) {
        return;
    }
    // PWM has fully stopped - LF_MOD is released back to GPIO.
    // Now ANT_NO_MOD() and the settle delay are effective.
    ANT_NO_MOD();
    bsp_delay_ms(2);  // let peak detector drain: ~2 ms time constant on LF_RSSI
    if (is_lf_field_exists()) {
        if (m_cycle_while_present && ++m_cycle_elapsed >= m_cycle_bursts) {
            m_cycle_elapsed = 0;
            if (m_cycle_gap_steps) {
                // Look like a removed card for the whole gap: keep the modulation
                // switch closed so the antenna is detuned and barely loads the
                // reader field (an idle resonant coil still looks like "card
                // present" to readers that wait for removal before reading the
                // next card), and turn the field LED off. The field can't be
                // sensed while the coil is shorted, so it is checked once when
                // the gap ends, and only then the next card is selected. Never
                // busy-wait for a multi-second gap in an ISR.
                m_gap_active = true;
                nrf_gpio_pin_set(LF_MOD);
                TAG_FIELD_LED_OFF()
                APP_ERROR_CHECK(app_timer_start(m_cycle_gap_timer,
                                                APP_TIMER_TICKS(100 * (uint32_t)m_cycle_gap_steps), NULL));
                return;
            }
            cycle_advance();
        }
        lpcomp_disable_safe();
        // Field still present - play another finite burst of the current card and check again.
        // In the per-field mode the card only changes on the next field appearance.
        nrfx_pwm_simple_playback(&m_broadcast, m_pwm_seq, playback_burst_frames(), NRFX_PWM_FLAG_STOP);
    } else {
        // Field gone - clean up.
        lf_field_lost();
    }
}

static void pwm_init(void) {
    nrfx_pwm_config_t cfg = NRFX_PWM_DEFAULT_CONFIG;
    cfg.output_pins[0] = LF_MOD;
    for (uint8_t i = 1; i < NRF_PWM_CHANNEL_COUNT; i++) {
        cfg.output_pins[i] = NRFX_PWM_PIN_NOT_USED;
    }
    cfg.irq_priority = APP_IRQ_PRIORITY_LOW;
    // All LF protocols scale onto the 16 MHz PWM base clock so any carrier
    // frequency (default 125 kHz or custom per-card frequencies) works uniformly
    // without changing PRESCALER between cards in a mixed cycle.
    cfg.base_clock = NRF_PWM_CLK_16MHz;
    cfg.count_mode = NRF_PWM_MODE_UP;
    cfg.load_mode = NRF_PWM_LOAD_WAVE_FORM;
    cfg.step_mode = NRF_PWM_STEP_AUTO;

    nrfx_err_t err_code = nrfx_pwm_init(&m_broadcast, &cfg, pwm_handler);
    APP_ERROR_CHECK(err_code);
}

static bool m_lf_hfclk_requested = false;
static bool m_lf_hfclk_pre_sd = false;
static volatile bool m_lf_hfclk_started = false;

static void lf_hfclk_started_cb(nrf_drv_clock_evt_type_t event) {
    if (event == NRF_DRV_CLOCK_EVT_HFCLK_STARTED) {
        m_lf_hfclk_started = true;
    }
}

static void lf_hfclk_request_sync(void) {
    if (m_lf_hfclk_requested) {
        return;
    }
    static nrf_drv_clock_handler_item_t clock_handler_item = {
        .event_handler = lf_hfclk_started_cb,
    };
    m_lf_hfclk_requested = true;
    m_lf_hfclk_pre_sd = !nrf_sdh_is_enabled();
    m_lf_hfclk_started = false;
    CRITICAL_REGION_ENTER();
    nrf_drv_clock_hfclk_request(&clock_handler_item);
    CRITICAL_REGION_EXIT();
    while (!m_lf_hfclk_started) {
    }
}

static void lf_hfclk_release(void) {
    if (!m_lf_hfclk_requested) {
        return;
    }
    m_lf_hfclk_requested = false;
    m_lf_hfclk_pre_sd = false;
    nrf_drv_clock_hfclk_release();
}

// The SoftDevice now owns the clock: transfer the pre-SoftDevice request to it
// so it keeps HFXO running and pairs with nrf_drv_clock_hfclk_release().
static void lf_sdh_state_handler(nrf_sdh_state_evt_t state, void *p_context) {
    (void)p_context;
    if (state == NRF_SDH_EVT_STATE_ENABLED && m_lf_hfclk_pre_sd) {
        m_lf_hfclk_pre_sd = false;
        sd_clock_hfclk_request();
    }
}

NRF_SDH_STATE_OBSERVER(m_lf_sdh_state_observer, 0) = {
    .handler = lf_sdh_state_handler,
};

static void lf_sense_enable(void) {
    if (!m_gap_timer_created) {
        APP_ERROR_CHECK(app_timer_create(&m_cycle_gap_timer, APP_TIMER_MODE_SINGLE_SHOT, cycle_gap_tick));
        m_gap_timer_created = true;
    }
    // PWM bit timing divides HFCLK by a fixed ratio. On HFINT (64 MHz RC,
    // +-1.5% at 25C after factory trim, wider over temperature) this gives a
    // chip-to-chip spread that NRZ readers - which see cumulative error across
    // runs of same-polarity bits with no intra-run resync - reject even when
    // Manchester/FSK readers don't. Holding HFXO brings the PWM clock to
    // +-40 ppm, which is also tight enough for differential PSK encodings
    // (e.g. IDTECK) where what the reader decodes are bit-to-bit phase
    // transitions, so absolute phase lock to the reader's carrier is not
    // required. The tag-mode antenna taps on this board are envelope-only,
    // which rules out coherent demodulation or phase-lock-based approaches,
    // but does not preclude the differential-phase encodings supported here.
    //
    // Request HFXO through nrf_drv_clock rather than calling sd_clock_hfclk_*
    // directly: sd_clock_hfclk_release() stops HFXO immediately with no
    // refcount, which would kill the 64 MHz clock underneath an active USB
    // session. Paired release in lf_sense_disable(). Both run in thread context.
    lf_hfclk_request_sync();

    lpcomp_init();
    pwm_init();  // use precise hardware pwm to broadcast card id
    if (is_lf_field_exists()) {
        lpcomp_event_handler(NRF_LPCOMP_EVENT_UP);
    }
}

static void lf_sense_disable(void) {
    cycle_gap_stop();
    m_is_lf_emulating = false;
    nrfx_pwm_uninit(&m_broadcast);
    NRF_LPCOMP->INTENCLR = LPCOMP_INTENCLR_UP_Msk;
    lpcomp_enable_safe();
    nrfx_lpcomp_uninit();
    m_lpcomp_enabled = false;
    m_pwm_seq = NULL;
    m_is_lf_emulating = false;
    lf_hfclk_release();
}

static enum {
    LF_SENSE_STATE_NONE,
    LF_SENSE_STATE_DISABLE,
    LF_SENSE_STATE_ENABLE,
} m_lf_sense_state = LF_SENSE_STATE_NONE;

/**
 * @brief switchLfFieldInductionToEnableTheState
 */
void lf_tag_125khz_sense_switch(bool enable) {
    // init modulation PIN as output PIN
    nrf_gpio_cfg_output(LF_MOD);
    // turn off mod, otherwise its hard to judge RSSI
    ANT_NO_MOD();

    if ((m_lf_sense_state == LF_SENSE_STATE_NONE || m_lf_sense_state == LF_SENSE_STATE_DISABLE) && enable) {
        // switch from disable -> enable
        m_lf_sense_state = LF_SENSE_STATE_ENABLE;
        lf_sense_enable();
    } else if (m_lf_sense_state == LF_SENSE_STATE_ENABLE && !enable) {
        // switch from enable -> disable
        m_lf_sense_state = LF_SENSE_STATE_DISABLE;
        lf_sense_disable();
    }
}

/** @brief lf card data loader
 * @param type     Refined tag type
 * @param buffer   Data buffer
 */
int lf_tag_data_loadcb(tag_specific_type_t type, tag_data_buffer_t *buffer) {
    m_profile_mode = false;
    m_profile_count = 0;
    m_profile_index = 0;
    m_profile_next_ready = false;
    m_profile_prefetch_needed = false;
    m_profile_reload_needed = false;
    m_profile_advance_on_lost = false;
    m_cycle_count = 1;
    m_cycle_index = m_cycle_elapsed = 0;
    m_cycle_while_present = false;
    m_cycle_bursts = 1;
    m_cycle_gap_steps = 0;
    m_cycle_record = NULL;
    // ensure buffer size is large enough for specific tag type,
    // so that tag data (e.g., card numbers) can be converted to corresponding pwm sequence here.
    const lf_tag_protocol_t *p = lf_protocol(type);
    if (p == NULL || buffer->length < p->id_size) {
        NRF_LOG_ERROR("no valid data exists in buffer for tag type: %d.", type);
        return 0;
    }
    m_tag_type = type;
    m_pwm_seq = p->proto->modulator(NULL, buffer->buffer);
    lf_pwm_scale_sequence(type, m_pwm_seq, lf_cycle_freq(buffer->buffer, buffer->length, 0));
    if (lf_cycle_has_list(buffer->buffer, buffer->length)) {
        // The other cards are modulated when their turn comes (cycle_select): a waveform can
        // take kilobytes, too much to keep one per card.
        m_cycle_record = buffer->buffer;
        m_cycle_count = buffer->buffer[LF_CYCLE_COUNT];
        lf_cycle_settings_t settings = lf_cycle_settings(buffer->buffer, buffer->length);
        m_cycle_while_present = settings.mode == LF_CYCLE_MODE_WHILE_PRESENT;
        m_cycle_bursts = settings.bursts;
        m_cycle_gap_steps = settings.silence;
        NRF_LOG_INFO("load lf data of type %d with %d cards finish.", type, m_cycle_count);
        return lf_cycle_has_custom_freqs(buffer->buffer, buffer->length) ? LF_CYCLE_SIZE : LF_CYCLE_SIZE_V5;
    }
    if (lf_cycle_valid(buffer->buffer, buffer->length) && lf_cycle_has_custom_freqs(buffer->buffer, buffer->length)) {
        NRF_LOG_INFO("load lf data of type %d at %lu Hz finish.", type, (unsigned long)lf_cycle_freq(buffer->buffer, buffer->length, 0));
        return LF_CYCLE_SIZE;
    }
    NRF_LOG_INFO("load lf data of type %d finish.", type);
    return p->id_size;
}

bool lf_tag_load_profile_list(uint8_t slot, uint16_t count, uint16_t start_index, uint8_t mode, uint8_t bursts, uint8_t silence) {
    m_profile_mode = false;
    m_profile_count = 0;
    m_profile_index = 0;
    m_profile_next_ready = false;
    m_profile_prefetch_needed = false;
    m_profile_reload_needed = false;
    m_profile_advance_on_lost = false;
    m_cycle_record = NULL;
    m_cycle_count = 1;
    m_cycle_index = m_cycle_elapsed = 0;
    m_cycle_while_present = false;
    m_cycle_bursts = 1;
    m_cycle_gap_steps = 0;
    if (!count || start_index >= count) return false;
    if (!profile_lf_entry(slot, start_index, m_profile_cur)) return false;
    if (!lf_modulate_profile_entry(m_profile_cur)) return false;
    m_profile_slot = slot;
    m_profile_count = count;
    m_profile_index = start_index;
    if (count > 1 && mode != PROFILE_MODE_MANUAL) {
        m_profile_mode = true;
        m_cycle_while_present = (mode == PROFILE_MODE_WHILE_PRESENT);
        m_cycle_bursts = bursts;
        m_cycle_gap_steps = silence;
        uint16_t next = (uint16_t)((start_index + 1u) % count);
        if (profile_lf_entry(slot, next, m_profile_next)) {
            m_profile_next_index = next;
            m_profile_next_ready = true;
        } else {
            m_profile_prefetch_needed = true;
        }
    }
    return true;
}

void lf_tag_clear_profile_state(void) {
    m_profile_mode = false;
    m_profile_count = 0;
    m_profile_index = 0;
    m_profile_next_ready = false;
    m_profile_prefetch_needed = false;
    m_profile_reload_needed = false;
    m_profile_advance_on_lost = false;
}

bool lf_tag_has_pwm_seq(void) {
    return m_pwm_seq != NULL;
}

bool lf_tag_restore_profile_sequence(uint8_t slot) {
    if (m_profile_count == 0 || m_profile_slot != slot) {
        return false;
    }
    if (m_profile_reload_needed) {
        if (profile_lf_entry(m_profile_slot, m_profile_index, m_profile_cur)) {
            m_profile_reload_needed = false;
            m_profile_prefetch_needed = true;
        }
    }
    return lf_modulate_profile_entry(m_profile_cur);
}

void lf_tag_profile_process(void) {
    if (!m_profile_mode || m_profile_count <= 1) return;
    if (m_profile_reload_needed && !m_is_lf_emulating) {
        uint8_t cur_entry[PROFILE_LF_ENTRY_SIZE];
        uint16_t target = m_profile_index;
        if (profile_lf_entry(m_profile_slot, target, cur_entry)) {
            CRITICAL_REGION_ENTER();
            if (!m_is_lf_emulating && m_profile_index == target) {
                memcpy(m_profile_cur, cur_entry, sizeof(m_profile_cur));
                lf_modulate_profile_entry(m_profile_cur);
                m_profile_reload_needed = false;
                m_profile_prefetch_needed = true;
            }
            CRITICAL_REGION_EXIT();
        }
    }
    if (m_profile_prefetch_needed) {
        uint16_t next = (uint16_t)((m_profile_index + 1u) % m_profile_count);
        uint8_t next_entry[PROFILE_LF_ENTRY_SIZE];
        if (profile_lf_entry(m_profile_slot, next, next_entry)) {
            CRITICAL_REGION_ENTER();
            if ((uint16_t)((m_profile_index + 1u) % m_profile_count) == next) {
                memcpy(m_profile_next, next_entry, sizeof(m_profile_next));
                m_profile_next_index = next;
                m_profile_next_ready = true;
                m_profile_prefetch_needed = false;
            }
            CRITICAL_REGION_EXIT();
        }
    }
}

void lf_tag_get_profile_pos(uint8_t slot, uint16_t count, uint8_t mode, uint16_t selected, uint16_t *index_out, bool *emulating_out) {
    bool is_active = (slot == tag_emulation_get_slot());
    bool emulating = is_active && m_is_lf_emulating;
    uint16_t index = selected < count ? selected : 0;
    if (count > 1 && mode != PROFILE_MODE_MANUAL) {
        if (is_active && m_profile_mode && m_profile_slot == slot && m_profile_index < count) {
            index = m_profile_index;
        } else {
            index = profile_runtime_pos_get(TAG_SENSE_LF, slot, count, index);
        }
    }
    *index_out = index;
    *emulating_out = emulating;
}

/** @brief LF card data save callback
 * @param type      Refined tag type
 * @param buffer    Data buffer
 * @return The length of the data that needs to be saved is that it does not save when 0
 */
int lf_tag_data_savecb(tag_specific_type_t type, tag_data_buffer_t *buffer) {
    // Make sure to load this tag before allowing saving
    if (m_tag_type != type) return 0;
    if (lf_cycle_prepare_save(buffer->buffer, buffer->length)) {
        if (buffer->buffer[LF_CYCLE_VERSION] == 6) {
            if (buffer->buffer[LF_CYCLE_COUNT] == 1 && !lf_cycle_has_custom_freqs(buffer->buffer, buffer->length)) {
                return lf_tag_id_size(type);
            }
            return LF_CYCLE_SIZE;
        }
        return LF_CYCLE_SIZE_V5;
    }
    return lf_tag_id_size(type);
}

bool lf_tag_data_factory(uint8_t slot, tag_specific_type_t tag_type, uint8_t *tag_id, uint16_t length) {
    // write data to flash
    tag_sense_type_t sense_type = get_sense_type_from_tag_type(tag_type);
    fds_slot_record_map_t map_info;  // Get the special card slot FDS record information
    get_fds_map_by_slot_sense_type_for_dump(slot, sense_type, &map_info);
    // Call the blocked FDS to write the function, and write the data of the specified field type of the card slot into the Flash
    bool ret = fds_write_sync(map_info.id, map_info.key, length, (uint8_t *)tag_id);
    if (ret) {
        NRF_LOG_INFO("Factory slot data success.");
    } else {
        NRF_LOG_ERROR("Factory slot data error.");
    }
    return ret;
}

/** @brief Id card deposit card number before callback
 * @param slot      Card slot number
 * @param tag_type  Refined tag type
 * @return Whether the format is successful, if the formatting is successful, it will return to True, otherwise False will be returned
 */
bool lf_tag_em410x_data_factory(uint8_t slot, tag_specific_type_t tag_type) {
    static const uint8_t tag_id_base[LF_EM410X_TAG_ID_SIZE] ALIGN_U32 = {0xDE, 0xAD, 0xBE, 0xEF, 0x88};
    static const uint8_t tag_id_electra[LF_EM410X_ELECTRA_TAG_ID_SIZE] ALIGN_U32 = {0xDE, 0xAD, 0xBE, 0xEF, 0x88,
                                                                                    0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
                                                                                   };

    switch (tag_type) {
        case TAG_TYPE_EM410X_ELECTRA:
            return lf_tag_data_factory(slot, tag_type, (uint8_t *)tag_id_electra, sizeof(tag_id_electra));
        case TAG_TYPE_EM410X:
        case TAG_TYPE_EM410X_16:
        case TAG_TYPE_EM410X_32:
        case TAG_TYPE_EM410X_64:
            return lf_tag_data_factory(slot, tag_type, (uint8_t *)tag_id_base, sizeof(tag_id_base));
        default:
            return false;
    }
}

/** @brief Id card deposit card number before callback
 * @param slot      Card slot number
 * @param tag_type  Refined tag type
 * @return Whether the format is successful, if the formatting is successful, it will return to True, otherwise False will be returned
 */
bool lf_tag_hidprox_data_factory(uint8_t slot, tag_specific_type_t tag_type) {
    // default id, must to align(4), more word...
    uint8_t tag_id[13] ALIGN_U32 = {0x01, 0x00, 0x00, 0x00, 0x64, 0x00, 0x00, 0x00, 0x51, 0x45, 0x00, 0x00, 0x00};
    return lf_tag_data_factory(slot, tag_type, tag_id, sizeof(tag_id));
}

/** @brief Id card deposit card number before callback
 * @param slot      Card slot number
 * @param tag_type  Refined tag type
 * @return Whether the format is successful, if the formatting is successful, it will return to True, otherwise False will be returned
 */
bool lf_tag_ioprox_data_factory(uint8_t slot, tag_specific_type_t tag_type) {
    uint8_t tag_id[16] ALIGN_U32 = {
        0x01, 0xAA, 0x30, 0x39, 0x00, 0x78, 0x6A, 0xA0, 0x33, 0x09, 0xCF, 0xEF, 0x00, 0x00, 0x00, 0x00
    };
    return lf_tag_data_factory(slot, tag_type, tag_id, sizeof(tag_id));
}

/** @brief Id card deposit card number before callback
 * @param slot      Card slot number
 * @param tag_type  Refined tag type
 * @return Whether the format is successful, if the formatting is successful, it will return to True, otherwise False will be returned
 */
bool lf_tag_viking_data_factory(uint8_t slot, tag_specific_type_t tag_type) {
    // default id
    uint8_t tag_id[4] ALIGN_U32 = {0xDE, 0xAD, 0xBE, 0xEF};
    return lf_tag_data_factory(slot, tag_type, tag_id, sizeof(tag_id));
}

bool lf_tag_pac_data_factory(uint8_t slot, tag_specific_type_t tag_type) {
    // default id: 8 ASCII bytes
    uint8_t tag_id[8] ALIGN_U32 = {'C', 'A', 'R', 'D', '0', '0', '0', '1'};
    return lf_tag_data_factory(slot, tag_type, tag_id, sizeof(tag_id));
}

bool lf_tag_jablotron_data_factory(uint8_t slot, tag_specific_type_t tag_type) {
    // default id: 5 bytes (top bit must be 0)
    uint8_t tag_id[5] ALIGN_U32 = {0x01, 0xB6, 0x69, 0x00, 0x00};
    return lf_tag_data_factory(slot, tag_type, tag_id, sizeof(tag_id));
}

/** @brief IDTECK default frame: preamble "IDTK" + 32-bit placeholder card data. */
bool lf_tag_idteck_data_factory(uint8_t slot, tag_specific_type_t tag_type) {
    uint8_t tag_id[LF_IDTECK_TAG_ID_SIZE] ALIGN_U32 = {
        0x49, 0x44, 0x54, 0x4B,   // "IDTK" preamble (MSB first)
        0xDE, 0xAD, 0xBE, 0xEF,   // default card data
    };
    return lf_tag_data_factory(slot, tag_type, tag_id, sizeof(tag_id));
}

/** @brief Indala default frame: 32-bit preamble + 32-bit placeholder payload. */
bool lf_tag_indala_data_factory(uint8_t slot, tag_specific_type_t tag_type) {
    uint8_t tag_id[LF_INDALA_TAG_ID_SIZE] ALIGN_U32 = {
        0xA0, 0x00, 0x00, 0x00,   // 64-bit Indala preamble (MSB first)
        0x80, 0x00, 0x00, 0x01,   // default card payload (bit 32 = 1)
    };
    return lf_tag_data_factory(slot, tag_type, tag_id, sizeof(tag_id));
}

/** @brief Pyramid default frame: full 128-bit on-air frame, replayed verbatim. */
bool lf_tag_pyramid_data_factory(uint8_t slot, tag_specific_type_t tag_type) {
    // A valid 26-bit Pyramid frame (preamble + Wiegand + parity + CRC-8/Maxim).
    uint8_t tag_id[LF_PYRAMID_TAG_ID_SIZE] ALIGN_U32 = {
        0x00, 0x01, 0x01, 0x4A, 0x3E, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x4A, 0xE3, 0x5E, 0x7F, 0x4F,
    };
    return lf_tag_data_factory(slot, tag_type, tag_id, sizeof(tag_id));
}

bool lf_tag_paradox_data_factory(uint8_t slot, tag_specific_type_t tag_type) {
    uint8_t tag_id[LF_PARADOX_TAG_ID_SIZE] ALIGN_U32 = {
        0x0F, 0x55, 0x55, 0x56, 0x95, 0x59, 0x6A, 0x6A, 0x99, 0x99, 0xA5, 0x9A,
    };
    return lf_tag_data_factory(slot, tag_type, tag_id, sizeof(tag_id));
}
