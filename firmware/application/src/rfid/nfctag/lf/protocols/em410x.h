#pragma once

#include "protocols.h"

extern const protocol em410x_64;
extern const protocol em410x_32;
extern const protocol em410x_16;
extern const protocol em410x_electra;

extern const protocol *em410x_protocols[];
extern size_t em410x_protocols_size;

const nrf_pwm_sequence_t *em410x_modulator_with_period(uint8_t *uid, uint16_t bit_ticks);

uint64_t em410x_raw_data(uint8_t* uid);
uint8_t em410x_t55xx_writer(uint8_t* uid, uint32_t* blks);
uint8_t em410x_electra_t55xx_writer(uint8_t* uid, uint32_t* blks);
