#ifndef WAKE_LOCK_H
#define WAKE_LOCK_H

#include <stdbool.h>
#include <stdint.h>

// Maximum time from button wake-up to the second press (in ms).
#define WAKE_LOCK_WINDOW_MS 550U

// Faster debounce while waiting for a quick double-press.
#define WAKE_LOCK_DEBOUNCE_MS 15U

// Retained in GPREGRET(1) when sleeping silently while a button is still held.
// On the subsequent release wakeup (SENSE_LOW -> pins low), the device returns
// straight to System OFF without waiting for the double-press window.
#define RESET_ON_WAKE_LOCK_HELD_Msk (1UL << 1)

#define WAKE_LOCK_BTN_A_Msk (1U << 0)
#define WAKE_LOCK_BTN_B_Msk (1U << 1)

typedef enum {
    WAKE_LOCK_INACTIVE = 0,         // Normal unlocked operation (or wake lock disabled)
    WAKE_LOCK_SLEEP_NOW,            // Immediate silent return to System OFF (held-button release)
    WAKE_LOCK_WAIT_RELEASE,         // Woke with a button down; wait for initial button(s) released
    WAKE_LOCK_WAIT_SECOND_PRESS,    // First press released; wait for any button pressed
    WAKE_LOCK_UNLOCKED_BY_BUTTON,   // Second press detected; main loop should announce unlock
} wake_lock_state_t;

typedef struct {
    wake_lock_state_t state;
    uint8_t initial_mask;           // Button(s) still held at boot
    uint8_t consume_release_mask;   // Ignore release of the unlocking press
} wake_lock_t;

void wake_lock_begin(wake_lock_t *wl, uint8_t btn_mask, bool prev_held);
void wake_lock_unlock_immediate(wake_lock_t *wl);
bool wake_lock_on_button_event(wake_lock_t *wl, uint8_t btn_bit, bool pressed, uint8_t all_btns_mask);
bool wake_lock_is_locked(const wake_lock_t *wl);
bool wake_lock_should_sleep_now(const wake_lock_t *wl);
bool wake_lock_take_button_unlock(wake_lock_t *wl);

#endif
