#include "lf_reader_data.h"

#include "bsp_delay.h"
#include "bsp_time.h"
#include "circular_buffer.h"
#include "lf_125khz_radio.h"
#include "protocols/viking.h"
#include "protocols/protocols.h"

#define NRF_LOG_MODULE_NAME viking_reader
#include "nrf_log.h"
#include "nrf_log_ctrl.h"
#include "nrf_log_default_backends.h"
NRF_LOG_MODULE_REGISTER();

#define VIKING_BUFFER_SIZE (128)
// 6144 carrier samples capture three continuous frames, or at least two
// full frames with a short inter-frame gap.
#define VIKING_CAPTURE_BYTES 768
#define VIKING_CAPTURE_TIMEOUT_MS 55

static uint8_t viking_samples[VIKING_CAPTURE_BYTES];

static circular_buffer cb;

// GPIO interrupt recovery function is used to detect the descending edge
static void viking_gpio_int0_cb(void) {
    uint32_t ticks = lf_125khz_radio_edge_interval();
    uint16_t count = ticks > UINT16_MAX ? UINT16_MAX : (uint16_t)ticks;
    cb_push_back(&cb, &count);
}

static void init_viking_hw(void) {
    register_rio_callback(viking_gpio_int0_cb);
    lf_125khz_radio_gpiote_capture_enable();
}

static void uninit_viking_hw(void) {
    unregister_rio_callback();
    lf_125khz_radio_gpiote_disable();
}

static bool viking_read_edges(uint8_t *data, uint32_t timeout_ms) {
    void *codec = viking.alloc();
    if (!codec) return false;
    viking.decoder.start(codec, 0);

    if (!cb_init(&cb, VIKING_BUFFER_SIZE, sizeof(uint16_t))) {
        viking.free(codec);
        return false;
    }
    init_viking_hw();
    start_lf_125khz_radio();

    bool ok = false;
    autotimer *p_at = bsp_obtain_timer(0);
    while (!ok && NO_TIMEOUT_1MS(p_at, timeout_ms)) {
        uint16_t val = 0;
        while (!ok && NO_TIMEOUT_1MS(p_at, timeout_ms) && cb_pop_front(&cb, &val)) {
            if (viking.decoder.feed(codec, val)) {
                memcpy(data, viking.get_data(codec), viking.data_size);
                ok = true;
                break;
            }
        }
    }

    bsp_return_timer(p_at);
    stop_lf_125khz_radio();
    uninit_viking_hw();
    cb_free(&cb);

    viking.free(codec);
    return ok;
}

bool viking_read(uint8_t *data, uint32_t timeout_ms) {
    if (timeout_ms < VIKING_CAPTURE_TIMEOUT_MS + 5) return viking_read_edges(data, timeout_ms);

    autotimer *timer = bsp_obtain_timer(0);
    start_lf_125khz_radio();
    bsp_delay_ms(2);
    bool captured = lf_125khz_radio_capture_bits(viking_samples, sizeof(viking_samples), VIKING_CAPTURE_TIMEOUT_MS);
    stop_lf_125khz_radio();
    bool ok = captured && viking_decode_samples(viking_samples, sizeof(viking_samples), data);
    uint32_t elapsed = timer->time;
    bsp_return_timer(timer);

    // Preserve the established edge reader for weak or disturbed waveforms
    // that did not form a complete sampled frame, within the original timeout.
    if (!ok && elapsed < timeout_ms) ok = viking_read_edges(data, timeout_ms - elapsed);
    return ok;
}
