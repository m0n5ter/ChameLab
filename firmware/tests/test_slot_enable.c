#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

#define PACKED __attribute__((packed))
#define TAG_MAX_SLOT_NUM 8
#define TAG_SENSE_LF 1
#define TAG_SENSE_HF 2
#define DEVICE_MODE_TAG 0
#define DEVICE_MODE_READER 1
#define STATUS_SUCCESS 0
#define STATUS_PAR_ERR 1
#define RGB_MAGENTA 0
#define NRF_LOG_INFO(...) ((void)0)

typedef struct { uint16_t status; } data_frame_tx_t;
static data_frame_tx_t response;
static bool enabled[TAG_MAX_SLOT_NUM][3];
static uint8_t active_slot, mode, sense_calls;
static uint8_t last_sense;
static bool last_enable;

static data_frame_tx_t *data_frame_make(uint16_t cmd, uint16_t status, uint16_t length, void *data) {
    (void)cmd; (void)length; (void)data;
    response.status = status;
    return &response;
}
static uint8_t get_device_mode(void) { return mode; }
static uint8_t tag_emulation_get_slot(void) { return active_slot; }
static void tag_emulation_slot_set_enable(uint8_t slot, uint8_t sense, bool value) {
    enabled[slot][sense] = value;
}
static bool is_slot_enabled(uint8_t slot, uint8_t sense) { return enabled[slot][sense]; }
static void tag_emulation_sense_switch(uint8_t sense, bool value) {
    // The reader already owns PWM0; attempting to start LF emulation here resets the device.
    assert(mode != DEVICE_MODE_READER);
    sense_calls++;
    last_sense = sense;
    last_enable = value;
}
static uint8_t tag_emulation_slot_find_next(uint8_t slot) { return (slot + 1) % TAG_MAX_SLOT_NUM; }
static void change_slot_auto(uint8_t slot) { active_slot = slot; }
static void set_slot_light_color(uint32_t color) { (void)color; }
static void light_up_by_slot(void) { }

#include "slot_enable_under_test.c"

static void check_enable(uint8_t device_mode, uint8_t slot, uint8_t sense, bool value) {
    memset(enabled, 1, sizeof(enabled));
    active_slot = 0;
    mode = device_mode;
    sense_calls = 0;
    uint8_t payload[] = {slot, sense, value};
    assert(cmd_processor_set_slot_enable(1006, 0, sizeof(payload), payload)->status == STATUS_SUCCESS);
    assert(enabled[slot][sense] == value);
    assert(active_slot == 0); // The other frequency is still enabled.
    assert(sense_calls == (device_mode == DEVICE_MODE_TAG && slot == 0 ? 1 : 0));
    if (sense_calls) {
        assert(last_sense == sense);
        assert(last_enable == value);
    }
}

int main(void) {
    for (uint8_t device_mode = DEVICE_MODE_TAG; device_mode <= DEVICE_MODE_READER; device_mode++) {
        for (uint8_t sense = TAG_SENSE_LF; sense <= TAG_SENSE_HF; sense++) {
            for (uint8_t value = 0; value <= 1; value++) {
                check_enable(device_mode, 0, sense, value);
                check_enable(device_mode, 3, sense, value);
            }
        }
        // Disabling the last frequency still advances to the next enabled slot.
        memset(enabled, 0, sizeof(enabled));
        active_slot = 0;
        mode = device_mode;
        sense_calls = 0;
        uint8_t payload[] = {0, TAG_SENSE_LF, 0};
        assert(cmd_processor_set_slot_enable(1006, 0, sizeof(payload), payload)->status == STATUS_SUCCESS);
        assert(active_slot == 1);
        assert(sense_calls == (device_mode == DEVICE_MODE_TAG ? 1 : 0));
    }
    puts("Slot enable respects reader radio ownership and tag sensing.");
    return 0;
}
