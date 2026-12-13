#pragma once

#include "protocols.h"
#include "utils/psk1.h"

// Indala 64-bit PSK1 frame layout: 32-bit fixed preamble (0xA0000000) + 32-bit payload.
#define INDALA_DATA_SIZE   LF_PSK1_64_DATA_SIZE
#define INDALA_BIT_COUNT   LF_PSK1_64_BIT_COUNT
#define INDALA_PREAMBLE    (0xA0000000U)   // 1010 + 28 zeros, MSB first on air
#define INDALA_RF_PER_BIT  LF_PSK1_RF32_PER_BIT
#define INDALA_PHASES      LF_PSK1_RF32_PHASES

typedef lf_psk1_rf32_decoder_t indala_codec;

extern const protocol indala;

uint8_t indala_t55xx_writer(uint8_t *uid, uint32_t *blks);
