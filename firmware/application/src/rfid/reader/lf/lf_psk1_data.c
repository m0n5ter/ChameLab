#include "lf_psk1_data.h"

#include <string.h>

#include "bsp_delay.h"
#include "bsp_time.h"
#include "lf_125khz_radio.h"
#include "lf_reader_generic.h"
#include "utils/psk1.h"

// Four complete 64-bit RF/32 PSK1 periods in one EasyDMA transfer (8192 samples,
// 65.536 ms). The legacy 2048-sample streaming driver restarts each buffer in its
// SAADC IRQ; BLE radio events can delay that restart right at a frame boundary
// and drop samples, flipping the RF/2 subcarrier phase. One-shot DMA needs no
// CPU service within the capture window and avoids the 12 KiB heap queue.
#define PSK1_FRAME_SAMPLES   (LF_PSK1_64_BIT_COUNT * LF_PSK1_RF32_PER_BIT)
#define PSK1_CAPTURE_SAMPLES (4 * PSK1_FRAME_SAMPLES)
#define PSK1_CAPTURE_BYTES   (PSK1_CAPTURE_SAMPLES * sizeof(nrf_saadc_value_t))
#define PSK1_CAPTURE_GUARD_MS 70
_Static_assert(sizeof(g_lf_capture_buf) >= PSK1_CAPTURE_BYTES, "Shared LF capture buffer too small for PSK1");

static nrf_saadc_value_t *const samples = (nrf_saadc_value_t *)g_lf_capture_buf;
static volatile bool samples_ready;

static void psk1_saadc_cb(nrf_saadc_value_t *buffer, size_t count) {
    samples_ready = buffer == samples && count == PSK1_CAPTURE_SAMPLES;
}

bool lf_psk1_read_protocol(const protocol *proto, uint8_t *data, uint32_t timeout_ms) {
    void *codec = proto->alloc();
    if (!codec) return false;

    stop_lf_125khz_radio();
    lf_125khz_radio_saadc_disable();
    bsp_delay_ms(50);
    start_lf_125khz_radio();
    bsp_delay_ms(10);

    bool ok = false;
    lf_capture_invalidate();
    samples_ready = false;
    autotimer *timer = bsp_obtain_timer(0);
    while (!ok && timeout_ms > PSK1_CAPTURE_GUARD_MS && NO_TIMEOUT_1MS(timer, timeout_ms - PSK1_CAPTURE_GUARD_MS)) {
        proto->decoder.start(codec, 0);
        samples_ready = false;
        lf_125khz_radio_saadc_capture_enable(psk1_saadc_cb, samples, PSK1_CAPTURE_SAMPLES);
        while (!samples_ready && NO_TIMEOUT_1MS(timer, timeout_ms)) {}
        lf_125khz_radio_saadc_disable();
        if (!samples_ready) break;
        for (unsigned n = 0; n < PSK1_CAPTURE_SAMPLES && !ok && NO_TIMEOUT_1MS(timer, timeout_ms); n++) {
            if (proto->decoder.feed(codec, (uint16_t)samples[n])) {
                memcpy(data, proto->get_data(codec), proto->data_size);
                ok = true;
            }
        }
    }
    bsp_return_timer(timer);
    stop_lf_125khz_radio();
    proto->free(codec);
    return ok;
}
