#ifndef DEVICE_STATE_H
#define DEVICE_STATE_H

#include <stdbool.h>
#include <stdint.h>

#define DEVICE_STATE_HEADER_SIZE 9
#define DEVICE_STATE_SIZE (DEVICE_STATE_HEADER_SIZE + 8 * 4)

// RAM-only invalidation counters. Safe to call from NFC IRQs; no I/O here.
void device_state_slot_changed(uint8_t slot);
void device_state_active_changed(void);
void device_state_subscribe(bool enabled);
void device_state_disconnect(void);
void device_state_snapshot(uint8_t *data);
// Main loop only; unsolicited packets never share a partially sent reply.
void device_state_process(void);

#endif
