#pragma once

#include "protocols.h"
#include "fskdemod.h"

#define FSK_FRAME_MAX_BITS 128

typedef bool (*fsk_frame_validate)(const uint8_t *bits, uint8_t *data);

typedef struct {
    uint8_t bits[FSK_FRAME_MAX_BITS];
    uint8_t bit_len;
} fsk_frame_phase_t;

typedef struct {
    fsk_t *modem;
    fsk_frame_phase_t phases[FSK_MAX_PHASES];
    uint8_t data[FSK_FRAME_MAX_BITS / 8];
    uint8_t bit_count;
    fsk_frame_validate validate;
} fsk_frame_codec_t;

void *fsk_frame_alloc(uint8_t bit_count, fsk_frame_validate validate);
void fsk_frame_free(void *codec);
uint8_t *fsk_frame_get_data(void *codec);
void fsk_frame_start(void *codec, uint8_t format_hint);
bool fsk_frame_feed(void *codec, uint16_t val);
nrf_pwm_sequence_t *fsk_frame_modulate(const uint8_t *buf, uint8_t bit_count);
