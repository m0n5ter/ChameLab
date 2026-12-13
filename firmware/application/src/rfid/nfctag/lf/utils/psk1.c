#include "psk1.h"

#include <stdlib.h>
#include <string.h>

#define LF_PSK1_64_PWM_ENTRIES (LF_PSK1_64_BIT_COUNT * LF_PSK1_RF32_SUBCYCLES_PER_BIT)

// Only one LF protocol is modulated at a time (lf_tag_em.c builds the active
// waveform while PWM is stopped), so PSK1 64-bit protocols share one sequence buffer.
static nrf_pwm_values_wave_form_t m_psk1_pwm_seq_vals[LF_PSK1_64_PWM_ENTRIES] = {};

static nrf_pwm_sequence_t m_psk1_pwm_seq = {
    .values.p_wave_form = m_psk1_pwm_seq_vals,
    .length = NRF_PWM_VALUES_LENGTH(m_psk1_pwm_seq_vals),
    .repeats = 0,
    .end_delay = 0,
};

// Extract bit at index `bit_idx` from a MSB-first bit stream stored in
// frame_bytes. bit_idx=0 is the MSB of frame_bytes[0].
static inline bool read_bit_msb_first(const uint8_t *frame_bytes, size_t bit_idx) {
    return (frame_bytes[bit_idx / 8] >> (7 - (bit_idx % 8))) & 1U;
}

// Extract the last bit of the frame (LSB of the last byte that contains a
// bit). For frames whose bit_count is not a multiple of 8 this still points
// at the final transmitted bit.
static inline bool read_last_bit(const uint8_t *frame_bytes, size_t bit_count) {
    size_t last_idx = bit_count - 1;
    return read_bit_msb_first(frame_bytes, last_idx);
}

size_t lf_psk1_build_sequence(const uint8_t *frame_bytes,
                              size_t bit_count,
                              nrf_pwm_values_wave_form_t *out_buf,
                              size_t out_capacity) {
    size_t required = bit_count * LF_PSK1_RF32_SUBCYCLES_PER_BIT;
    if (required > out_capacity) {
        return 0;
    }

    bool phase = false;
    bool last_bit = read_last_bit(frame_bytes, bit_count);

    size_t k = 0;
    for (size_t bit_idx = 0; bit_idx < bit_count; bit_idx++) {
        bool cur_bit = read_bit_msb_first(frame_bytes, bit_idx);
        if (cur_bit != last_bit) {
            phase = !phase;
        }
        last_bit = cur_bit;

        uint16_t pol = phase ? (1U << 15) : 0;
        for (size_t c = 0; c < LF_PSK1_RF32_SUBCYCLES_PER_BIT; c++) {
            out_buf[k].channel_0 = pol | LF_PSK1_SUBCARRIER_DUTY;
            out_buf[k].channel_1 = 0;
            out_buf[k].channel_2 = 0;
            out_buf[k].counter_top = LF_PSK1_SUBCARRIER_TOP;
            k++;
        }
    }

    return k;
}

lf_psk1_rf32_decoder_t *lf_psk1_rf32_alloc(uint32_t preamble) {
    lf_psk1_rf32_decoder_t *d = calloc(1, sizeof(lf_psk1_rf32_decoder_t));
    if (d) {
        d->preamble = preamble;
    }
    return d;
}

void lf_psk1_rf32_free(void *codec) {
    free(codec);
}

uint8_t *lf_psk1_rf32_get_data(void *codec) {
    return ((lf_psk1_rf32_decoder_t *)codec)->data;
}

void lf_psk1_rf32_decoder_start(void *codec, uint8_t format) {
    (void)format;
    lf_psk1_rf32_decoder_t *d = (lf_psk1_rf32_decoder_t *)codec;
    uint32_t preamble = d->preamble;
    memset(d, 0, sizeof(*d));
    d->preamble = preamble;
}

static bool psk1_select_frame(lf_psk1_rf32_decoder_t *d) {
    uint32_t strongest = 0, best_score = 0, best_peak = 0;
    uint64_t best_frame = 0;
    for (unsigned i = 0; i < LF_PSK1_RF32_PHASES; i++) {
        const lf_psk1_rf32_lane_t *lane = &d->lanes[i];
        if (!lane->have_previous || lane->bits_seen - lane->previous_at > 2) continue;
        if (lane->confidence > strongest) strongest = lane->confidence;
        if (!lane->confirmed) continue;
        unsigned votes = 0;
        uint32_t score = 0, peak = 0;
        for (unsigned j = 0; j < LF_PSK1_RF32_PHASES; j++) {
            const lf_psk1_rf32_lane_t *other = &d->lanes[j];
            if (!other->confirmed || other->previous != lane->previous ||
                    other->bits_seen - other->previous_at > 2) continue;
            votes++;
            score += other->confidence;
            if (other->confidence > peak) peak = other->confidence;
        }
        if (votes >= 3 && score > best_score) {
            best_score = score;
            best_peak = peak;
            best_frame = lane->previous;
        }
    }
    if (!best_score || best_peak * 4 < strongest * 3) return false;
    for (unsigned i = 0; i < LF_PSK1_64_DATA_SIZE; i++) {
        d->data[i] = (uint8_t)(best_frame >> (56 - i * 8));
    }
    return true;
}

// PSK1 uses an RF/2 subcarrier: at one ADC sample per carrier cycle its phase
// is the sign of sum((-1)^n * sample[n]). A rolling RF/32 window cancels DC;
// all window phases tolerate acquisition anywhere within a bit. Preserve
// signed ADC samples here: unlike the FSK readers, this is a phase correlation.
bool lf_psk1_rf32_decoder_feed(void *codec, uint16_t val) {
    lf_psk1_rf32_decoder_t *d = (lf_psk1_rf32_decoder_t *)codec;
    if (d->settle && --d->settle == 0 && psk1_select_frame(d)) return true;
    int16_t sample = (int16_t)val;
    int32_t delta = (int32_t)sample - d->samples[d->position];
    d->samples[d->position] = sample;
    d->correlation += (d->position & 1) ? -delta : delta;
    d->position = (d->position + 1) % LF_PSK1_RF32_PER_BIT;
    if (d->filled < LF_PSK1_RF32_PER_BIT) d->filled++;
    if (++d->step < LF_PSK1_RF32_PER_BIT / LF_PSK1_RF32_PHASES) return false;
    d->step = 0;
    lf_psk1_rf32_lane_t *lane = &d->lanes[d->lane];
    d->lane = (d->lane + 1) % LF_PSK1_RF32_PHASES;
    if (d->filled < LF_PSK1_RF32_PER_BIT) return false;

    lane->bits = (lane->bits << 1) | (d->correlation > 0);
    lane->bits_seen++;
    lane->energy += d->correlation < 0 ? -d->correlation : d->correlation;
    if (lane->count < LF_PSK1_64_BIT_COUNT) lane->count++;
    if (lane->count < LF_PSK1_64_BIT_COUNT) return false;

    uint64_t frame = lane->bits;
    if ((uint32_t)(frame >> 32) == (uint32_t)~d->preamble) frame = ~frame;
    if ((uint32_t)(frame >> 32) != d->preamble) return false;

    uint32_t span = lane->bits_seen - lane->previous_at;
    lane->confidence = (lane->energy - lane->previous_energy) / span;
    lane->confirmed = lane->have_previous && lane->previous == frame && span >= LF_PSK1_64_BIT_COUNT;
    lane->previous = frame;
    lane->have_previous = true;
    lane->previous_at = lane->bits_seen;
    lane->previous_energy = lane->energy;
    if (lane->confirmed && !d->settle) d->settle = LF_PSK1_RF32_PER_BIT;
    return false;
}

const nrf_pwm_sequence_t *lf_psk1_64_modulator(void *codec, uint8_t *buf) {
    (void)codec;
    size_t n = lf_psk1_build_sequence(buf, LF_PSK1_64_BIT_COUNT,
                                      m_psk1_pwm_seq_vals, LF_PSK1_64_PWM_ENTRIES);
    m_psk1_pwm_seq.length = (uint16_t)(n * 4);
    return &m_psk1_pwm_seq;
}

uint8_t lf_psk1_64_t55xx_writer(uint32_t config, const uint8_t *uid, uint32_t *blks) {
    uint32_t hi = 0, lo = 0;
    for (int i = 0; i < 4; i++) hi = (hi << 8) | uid[i];
    for (int i = 4; i < 8; i++) lo = (lo << 8) | uid[i];
    blks[0] = config;
    blks[1] = hi;
    blks[2] = lo;
    return LF_PSK1_64_T55XX_BLOCK_COUNT;
}
