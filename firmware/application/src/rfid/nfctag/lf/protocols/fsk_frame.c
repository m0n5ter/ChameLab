#include "fsk_frame.h"

#include <stdlib.h>
#include <string.h>

#include "nrf_pwm.h"
#include "tag_base_type.h"

// FSK2a, RF/50. A stored bit value of 0 is sent as fc/8 (high sub-carrier) and
// 1 as fc/10. Verified against a real Farpointe tag captured with this device:
// the leading preamble zeros are fc/8 and the bit values match the tag exactly.
//
// Keep each RF/50 bit boundary aligned even when fc/8 does not divide 50.
#define FSK_FRAME_FC_HI_TOP (8)    // fc/8  @ 125kHz base (bit value 0)
#define FSK_FRAME_FC_LO_TOP (10)   // fc/10 @ 125kHz base (bit value 1)
#define FSK_FRAME_BIT_TICKS (50)   // RF/50: carrier ticks per data bit

// Worst case is all-fc/8: ceil(128*50/8) = 800 cycles. Round up for headroom.
static nrf_pwm_values_wave_form_t m_fsk_frame_pwm_seq_vals[FSK_FRAME_MAX_BITS * 7] = {};

static nrf_pwm_sequence_t m_fsk_frame_pwm_seq = {
    .values.p_wave_form = m_fsk_frame_pwm_seq_vals,
    .length = NRF_PWM_VALUES_LENGTH(m_fsk_frame_pwm_seq_vals),
    .repeats = 0,
    .end_delay = 0,
};

void *fsk_frame_alloc(uint8_t bit_count, fsk_frame_validate validate) {
    fsk_frame_codec_t *d = (fsk_frame_codec_t *)malloc(sizeof(fsk_frame_codec_t));
    if (!d) return NULL;
    memset(d, 0, sizeof(*d));
    d->bit_count = bit_count;
    d->validate = validate;
    // RF/50 FSK demod, same modulation / bitrate as HID Prox, with a bit from
    // every window phase. Enable the running DC baseline tracker: the raw
    // 14-bit ADC DC otherwise swamps the fc/8 bin and pins every bit to 0.
    d->modem = fsk_alloc(FSK_BITRATE_HID);
    if (d->modem) {
        d->modem->dc_block = true;
        d->modem->align = true;
    }
    return d;
}

void fsk_frame_free(void *codec) {
    fsk_frame_codec_t *d = (fsk_frame_codec_t *)codec;
    if (!d) return;
    fsk_free(d->modem);
    free(d);
}

uint8_t *fsk_frame_get_data(void *codec) {
    return ((fsk_frame_codec_t *)codec)->data;
}

// FSK2a modulator: replay the raw frame MSB-first as a PWM sequence,
// keeping every bit boundary aligned to RF/50 via a tick-count accumulator.
nrf_pwm_sequence_t *fsk_frame_modulate(const uint8_t *buf, uint8_t bit_count) {

    int k = 0;
    uint32_t emitted = 0;  // total carrier ticks emitted so far

    for (int bi = 0; bi < bit_count; bi++) {
        bool bit = (buf[bi >> 3] >> (7 - (bi & 7))) & 1u;
        uint16_t top = bit ? FSK_FRAME_FC_LO_TOP : FSK_FRAME_FC_HI_TOP;
        uint32_t boundary = (uint32_t)(bi + 1) * FSK_FRAME_BIT_TICKS;

        // Emit whole sub-carrier cycles until we reach this bit's tick boundary.
        while (emitted < boundary) {
            m_fsk_frame_pwm_seq_vals[k].channel_0   = top / 2;  // 50% duty
            m_fsk_frame_pwm_seq_vals[k].counter_top = top;
            k++;
            emitted += top;
        }
    }

    m_fsk_frame_pwm_seq.length = (uint16_t)(k * 4);
    return &m_fsk_frame_pwm_seq;
}

void fsk_frame_start(void *codec, uint8_t format_hint) {
    (void)format_hint;
    fsk_frame_codec_t *d = (fsk_frame_codec_t *)codec;
    for (uint8_t i = 0; i < FSK_MAX_PHASES; i++) {
        d->phases[i].bit_len = 0;
    }
    memset(d->data, 0, sizeof(d->data));
}

bool fsk_frame_feed(void *codec, uint16_t val) {
    fsk_frame_codec_t *d = (fsk_frame_codec_t *)codec;
    if (!d || !d->modem) return false;

    bool bit = false;
    if (!fsk_feed(d->modem, val, &bit) || d->modem->out_phase >= FSK_MAX_PHASES) {
        return false;
    }
    fsk_frame_phase_t *ph = &d->phases[d->modem->out_phase];
    if (ph->bit_len < d->bit_count) {
        ph->bits[ph->bit_len++] = bit ? 1u : 0u;
        if (ph->bit_len < d->bit_count) return false;
    } else {
        memmove(ph->bits, ph->bits + 1, d->bit_count - 1);
        ph->bits[d->bit_count - 1] = bit ? 1u : 0u;
    }
    if (!d->validate(ph->bits, d->data)) {
        return false;
    }
    for (uint8_t i = 0; i < FSK_MAX_PHASES; i++) {
        d->phases[i].bit_len = 0;
    }
    return true;
}
