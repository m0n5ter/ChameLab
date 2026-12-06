#pragma once

#include <stdint.h>

#include "tag_base_type.h"

// Returns the PWM counter top for an experimental EM410X profile, or zero for Standard/invalid.
// The profile values are timing labels; they are not measured reader carrier frequencies.
uint16_t lf_emulation_profile_counter_top(tag_specific_type_t type, uint8_t profile);
