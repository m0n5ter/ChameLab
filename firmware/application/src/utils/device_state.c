#include "device_state.h"
#include <string.h>
#include "app_util_platform.h"
#include "app_status.h"
#include "battery_health.h"
#include "ble_main.h"
#include "data_cmd.h"
#include "dataframe.h"
#include "rfid_main.h"
#include "usb_main.h"

static volatile uint32_t m_revisions[8];
static volatile bool m_subscribed;
static uint8_t m_sent[DEVICE_STATE_SIZE];

void device_state_slot_changed(uint8_t slot) {
    if (slot >= 8) return;
    CRITICAL_REGION_ENTER();
    m_revisions[slot]++;
    CRITICAL_REGION_EXIT();
}

void device_state_active_changed(void) {
    device_state_slot_changed(tag_emulation_get_slot());
}

void device_state_snapshot(uint8_t *data) {
    CRITICAL_REGION_ENTER();
    data[0] = 1;
    data[1] = tag_emulation_get_slot();
    data[2] = get_device_mode() == DEVICE_MODE_READER ? 1 : 0;
    data[3] = g_is_tag_emulating ? 1 : 0;
    data[4] = 0;
    data[5] = batt_lvl_in_milli_volts >> 8;
    data[6] = batt_lvl_in_milli_volts;
    data[7] = percentage_batt_lvl;
    data[8] = battery_health_to_code(battery_health_from_measurement(batt_lvl_in_milli_volts, percentage_batt_lvl));
    for (uint8_t i = 0; i < 8; i++) {
        uint32_t value = m_revisions[i];
        for (uint8_t j = 0; j < 4; j++) data[9 + i * 4 + j] = value >> (24 - j * 8);
    }
    CRITICAL_REGION_EXIT();
}

void device_state_subscribe(bool enabled) {
    device_state_snapshot(m_sent);
    m_subscribed = enabled;
}

void device_state_disconnect(void) {
    m_subscribed = false;
}

void device_state_process(void) {
    if (!m_subscribed) return;
    uint8_t state[DEVICE_STATE_SIZE];
    device_state_snapshot(state);
    if (memcmp(state, m_sent, sizeof(state)) == 0) return;
    for (uint8_t i = 0; i < 8; i++) {
        if (memcmp(state + 9 + i * 4, m_sent + 9 + i * 4, 4) != 0) state[4] |= 1u << i;
    }
    // 19 bytes including framing: one notification even with the minimum BLE MTU.
    data_frame_tx_t *frame = data_frame_make(DATA_EVENT_DEVICE_STATE, STATUS_SUCCESS, DEVICE_STATE_HEADER_SIZE, state);
    bool sent = is_usb_working()
        ? usb_cdc_try_event(frame->buffer, frame->length)
        : is_nus_working() && nus_try_event(frame->buffer, frame->length);
    if (sent) {
        state[4] = 0;
        memcpy(m_sent, state, sizeof(state));
    }
}
