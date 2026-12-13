#pragma once

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#include "nrf_pwm.h"

// Shared PSK1 (BPSK on a carrier/2 subcarrier) tag-emulation and RF/32
// 64-bit decoding/writing helpers.
//
// The tag-emulation PWM path uses a 1 MHz base clock (see tag_base_type.h
// IS_PSK1_TYPE and lf_tag_em.c pwm_init), so one tick is 1 us. With
// counter_top=16 each PWM entry spans one 16 us subcarrier cycle.
#define LF_PSK1_SUBCARRIER_TOP          (16)
#define LF_PSK1_SUBCARRIER_DUTY         (8)
#define LF_PSK1_RF32_SUBCYCLES_PER_BIT  (16)

#define LF_PSK1_64_DATA_SIZE            (8)
#define LF_PSK1_64_BIT_COUNT            (64)
#define LF_PSK1_RF32_PER_BIT            (32)
#define LF_PSK1_RF32_PHASES             (32)
#define LF_PSK1_64_T55XX_BLOCK_COUNT    (3)

typedef struct {
    uint64_t bits;
    uint64_t previous;
    uint8_t count;
    bool have_previous;
    bool confirmed;
    uint32_t bits_seen;
    uint32_t energy;
    uint32_t previous_energy;
    uint32_t previous_at;
    uint32_t confidence;
} lf_psk1_rf32_lane_t;

typedef struct {
    uint8_t data[LF_PSK1_64_DATA_SIZE];
    int16_t samples[LF_PSK1_RF32_PER_BIT];
    int32_t correlation;
    uint8_t position;
    uint8_t filled;
    uint8_t step;
    uint8_t lane;
    uint8_t settle;
    uint32_t preamble;
    lf_psk1_rf32_lane_t lanes[LF_PSK1_RF32_PHASES];
} lf_psk1_rf32_decoder_t;

// Build a PSK1 wave-form PWM sequence for a frame transmitted MSB first.
size_t lf_psk1_build_sequence(const uint8_t *frame_bytes,
                              size_t bit_count,
                              nrf_pwm_values_wave_form_t *out_buf,
                              size_t out_capacity);

// Shared 64-bit PSK1 RF/32 decoder, PWM modulator and T5577 block builder.
lf_psk1_rf32_decoder_t *lf_psk1_rf32_alloc(uint32_t preamble);
void lf_psk1_rf32_free(void *codec);
uint8_t *lf_psk1_rf32_get_data(void *codec);
void lf_psk1_rf32_decoder_start(void *codec, uint8_t format);
bool lf_psk1_rf32_decoder_feed(void *codec, uint16_t val);
const nrf_pwm_sequence_t *lf_psk1_64_modulator(void *codec, uint8_t *buf);
uint8_t lf_psk1_64_t55xx_writer(uint32_t config, const uint8_t *uid, uint32_t *blks);
