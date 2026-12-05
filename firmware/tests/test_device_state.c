#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "device_state.h"
#include "dataframe.h"
#include "data_cmd.h"
#include "app_status.h"
#include "battery_health.h"

#define CRITICAL_REGION_ENTER() ((void)0)
#define CRITICAL_REGION_EXIT() ((void)0)
#define DEVICE_MODE_READER 1

static uint8_t active_slot, mode;
static bool g_is_tag_emulating, usb = true, ble, accept = true;
static uint16_t batt_lvl_in_milli_volts = 3800;
static uint8_t percentage_batt_lvl = 65;
static unsigned sends;
static uint8_t payload[DEVICE_STATE_HEADER_SIZE];
static uint8_t encoded[32];
static data_frame_tx_t frame = { encoded, 0 };

static uint8_t tag_emulation_get_slot(void) { return active_slot; }
static uint8_t get_device_mode(void) { return mode; }
static bool is_usb_working(void) { return usb; }
static bool is_nus_working(void) { return ble; }
static bool try_event(uint16_t length) {
    assert(length == 19); // One complete frame fits the minimum NUS notification.
    if (!accept) return false;
    sends++;
    return true;
}
static bool usb_cdc_try_event(const void *buffer, uint16_t length) {
    assert(buffer == encoded && usb);
    return try_event(length);
}
static bool nus_try_event(uint8_t *buffer, uint16_t length) {
    assert(buffer == encoded && ble && !usb);
    return try_event(length);
}
data_frame_tx_t *data_frame_make(uint16_t cmd, uint16_t status, uint16_t length, uint8_t *data) {
    assert(cmd == DATA_EVENT_DEVICE_STATE && status == STATUS_SUCCESS && length == sizeof(payload));
    memcpy(payload, data, length);
    frame.length = length + 10;
    return &frame;
}

// Generated from the production module, with hardware includes replaced by the above stubs.
#include "device_state_under_test.c"

int main(void) {
    uint8_t state[DEVICE_STATE_SIZE];
    device_state_slot_changed(8); // Out of range must not corrupt the counters.
    device_state_subscribe(true);
    device_state_process();
    assert(sends == 0);
    device_state_slot_changed(2);
    device_state_slot_changed(2);
    accept = false;
    device_state_process();
    assert(sends == 0);
    active_slot = 4;
    device_state_active_changed();
    accept = true;
    device_state_process();
    assert(sends == 1 && payload[1] == 4 && payload[4] == ((1 << 2) | (1 << 4)));
    device_state_process();
    assert(sends == 1);
    device_state_snapshot(state);
    assert(state[4] == 0 && state[9 + 2 * 4 + 3] == 2 && state[9 + 4 * 4 + 3] == 1);
    // Wrap is still a change; counters are compared by inequality, not ordering.
    m_revisions[2] = UINT32_MAX;
    device_state_subscribe(true);
    device_state_slot_changed(2);
    device_state_process();
    assert(sends == 2 && payload[4] == (1 << 2));
    usb = false;
    ble = true;
    g_is_tag_emulating = true;
    mode = DEVICE_MODE_READER;
    percentage_batt_lvl = 64;
    device_state_process();
    assert(sends == 3 && payload[2] == 1 && payload[3] == 1 && payload[4] == 0 && payload[7] == 64);
    device_state_disconnect();
    device_state_slot_changed(0);
    device_state_process();
    assert(sends == 3);
    device_state_subscribe(true);
    device_state_process();
    assert(sends == 3);
    device_state_subscribe(false);
    percentage_batt_lvl = 63;
    device_state_process();
    assert(sends == 3);
    puts("Device state subscription, coalescing, retry, revisions and transport checks passed.");
    return 0;
}
