#pragma once

#include <stdbool.h>
#include <stdint.h>

#include "protocols/protocols.h"

bool lf_psk1_read_protocol(const protocol *proto, uint8_t *data, uint32_t timeout_ms);
