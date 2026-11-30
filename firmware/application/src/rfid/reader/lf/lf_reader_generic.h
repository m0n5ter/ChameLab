#pragma once

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

/*
 * Capture raw ADC samples from the LF antenna field.
 *
 * The SAADC samples at the PWM period rate (125kHz = 8µs/sample).
 * Each sample is an 8-bit value (signed ADC clamped to zero, >> 5,
 * then clamped to 0xFF).
 * A steady carrier reads ~0x80-0x82; a gap reads noticeably lower.
 *
 * @param data        Output buffer for raw samples
 * @param maxlen      Max bytes to capture (max LF_SNIFF_MAX_SAMPLES; transport fetches chunks)
 * @param timeout_ms  Stop after this many ms even if buffer not full
 * @param outlen      Actual number of bytes written
 * @return            true on success
 */
/** Maximum bytes a single raw capture can return in legacy (single-frame) mode. */
#define LF_SNIFF_LEGACY_MAX_SAMPLES  4000
/** Maximum bytes a chunked LF sniff capture stores in the shared capture buffer. */
#define LF_SNIFF_MAX_SAMPLES         32768

extern uint8_t g_lf_capture_buf[LF_SNIFF_MAX_SAMPLES];
// Changes whenever a writer takes ownership of the shared LF snapshot.
extern uint32_t g_lf_capture_id;
void lf_capture_invalidate(void);

bool raw_read_to_buffer(uint8_t *data, size_t maxlen, uint32_t timeout_ms, size_t *outlen);
