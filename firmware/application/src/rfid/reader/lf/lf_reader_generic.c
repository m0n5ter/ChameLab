#include "lf_reader_generic.h"
#include "lf_reader_data.h"

#include "bsp_delay.h"
#include "bsp_wdt.h"
#include "bsp_time.h"
#include "lf_125khz_radio.h"
#include "protocols/protocols.h"

#define NRF_LOG_MODULE_NAME lfgeneric
#include "nrf_log.h"
#include "nrf_log_ctrl.h"
#include "nrf_log_default_backends.h"
NRF_LOG_MODULE_REGISTER();

/* Shared 32 KiB capture buffer (used by LF_SNIFF as 8-bit samples and by PAC as 16-bit SAADC DMA). */
uint8_t g_lf_capture_buf[LF_SNIFF_MAX_SAMPLES] __attribute__((aligned(4)));
uint32_t g_lf_capture_id;

void lf_capture_invalidate(void) {
    if (++g_lf_capture_id == 0) ++g_lf_capture_id;
    pac_invalidate_capture();
}

static size_t append_scaled_samples(uint8_t *dst, size_t outlen, size_t maxlen,
                                    const nrf_saadc_value_t *src, size_t count) {
    for (size_t i = 0; i < count && outlen < maxlen; i++) {
        /* Clamp before unsigned shift so negative noise stays 0, then 14-bit -> 8-bit. */
        uint16_t val = src[i] < 0 ? 0u : (uint16_t)src[i];
        val = val >> 5;
        dst[outlen++] = val > 0xff ? 0xff : (uint8_t)val;
    }
    return outlen;
}

bool raw_read_to_buffer(uint8_t *data, size_t maxlen, uint32_t timeout_ms, size_t *outlen) {
    *outlen = 0;
    if (maxlen == 0) {
        return true;
    }

    start_lf_125khz_radio();

    /* Wait for antenna to settle before capturing.
     * The LC circuit rings for ~400us on field startup, then takes
     * another ~800us to reach steady state. Skip 2ms to be safe. */
    bsp_delay_ms(2);

    lf_125khz_radio_saadc_continuous_enable();
    bool ok = true;

    autotimer *p_at = bsp_obtain_timer(0);
    while (*outlen < maxlen && NO_TIMEOUT_1MS(p_at, timeout_ms)) {
        nrf_saadc_value_t *buf = NULL;
        size_t count = lf_125khz_radio_saadc_continuous_read(&buf);
        if (count == SIZE_MAX) { ok = false; break; }
        if (count > 0 && buf != NULL) {
            *outlen = append_scaled_samples(data, *outlen, maxlen, buf, count);
            lf_125khz_radio_saadc_continuous_next();
        }
        bsp_wdt_feed();  /* prevent watchdog reset during captures */
    }

    bsp_return_timer(p_at);
    nrf_saadc_value_t *tail = NULL;
    size_t tail_count = lf_125khz_radio_saadc_continuous_stop(&tail);
    if (tail_count == SIZE_MAX) ok = false;
    if (ok && *outlen < maxlen && tail_count > 0 && tail != NULL) {
        *outlen = append_scaled_samples(data, *outlen, maxlen, tail, tail_count);
    }
    stop_lf_125khz_radio();

    if (!ok) *outlen = 0;
    return ok;
}
