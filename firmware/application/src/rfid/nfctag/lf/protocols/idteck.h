#pragma once

#include "protocols.h"
#include "utils/psk1.h"

// IDTECK frame layout: 32-bit fixed preamble + 32-bit card payload.
#define IDTECK_DATA_SIZE   LF_PSK1_64_DATA_SIZE
#define IDTECK_BIT_COUNT   LF_PSK1_64_BIT_COUNT
#define IDTECK_PREAMBLE    (0x4944544BU)   // ASCII "IDTK", MSB first on air
#define IDTECK_RF_PER_BIT  LF_PSK1_RF32_PER_BIT
#define IDTECK_PHASES      LF_PSK1_RF32_PHASES

typedef lf_psk1_rf32_lane_t idteck_lane;
typedef lf_psk1_rf32_decoder_t idteck_codec;

extern const protocol idteck;

uint8_t idteck_t55xx_writer(uint8_t *uid, uint32_t *blks);
