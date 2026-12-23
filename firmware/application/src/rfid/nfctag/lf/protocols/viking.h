#pragma once

#include "protocols.h"

extern const protocol viking;

// Packed comparator samples, one bit per carrier cycle, MSB first.
bool viking_decode_samples(const uint8_t *samples, size_t size, uint8_t *data);

uint8_t viking_t55xx_writer(uint8_t* uid, uint32_t* blks);
