#include <assert.h>
#include <stdio.h>
#include "wake_lock.h"

static void double_press_same_button_unlocks_and_consumes_release(void) {
    wake_lock_t wl = {0};
    // Boot while button A is still held from the waking press.
    wake_lock_begin(&wl, WAKE_LOCK_BTN_A_Msk, false);
    assert(wake_lock_is_locked(&wl));
    assert(!wake_lock_should_sleep_now(&wl));

    // Release first press.
    assert(wake_lock_on_button_event(&wl, WAKE_LOCK_BTN_A_Msk, false, 0));
    assert(wake_lock_is_locked(&wl));

    // Second press unlocks immediately and is consumed.
    assert(wake_lock_on_button_event(&wl, WAKE_LOCK_BTN_A_Msk, true, WAKE_LOCK_BTN_A_Msk));
    assert(!wake_lock_is_locked(&wl));
    assert(wake_lock_take_button_unlock(&wl));
    assert(!wake_lock_take_button_unlock(&wl));

    // Releasing the unlocking press must be consumed so it does not switch slots.
    assert(wake_lock_on_button_event(&wl, WAKE_LOCK_BTN_A_Msk, false, 0));

    // Subsequent presses work normally.
    assert(!wake_lock_on_button_event(&wl, WAKE_LOCK_BTN_A_Msk, true, WAKE_LOCK_BTN_A_Msk));
    assert(!wake_lock_on_button_event(&wl, WAKE_LOCK_BTN_A_Msk, false, 0));
}

static void fast_tap_released_before_boot_unlocks_on_any_button(void) {
    wake_lock_t wl = {0};
    // First tap was already released by the time boot completed.
    wake_lock_begin(&wl, 0, false);
    assert(wake_lock_is_locked(&wl));

    // Pressing button B unlocks.
    assert(wake_lock_on_button_event(&wl, WAKE_LOCK_BTN_B_Msk, true, WAKE_LOCK_BTN_B_Msk));
    assert(!wake_lock_is_locked(&wl));
    assert(wake_lock_take_button_unlock(&wl));

    // Button A can be used immediately while B is still held; B's release is consumed.
    assert(!wake_lock_on_button_event(&wl, WAKE_LOCK_BTN_A_Msk, true, WAKE_LOCK_BTN_A_Msk | WAKE_LOCK_BTN_B_Msk));
    assert(wake_lock_on_button_event(&wl, WAKE_LOCK_BTN_B_Msk, false, WAKE_LOCK_BTN_A_Msk));
    assert(!wake_lock_on_button_event(&wl, WAKE_LOCK_BTN_A_Msk, false, 0));
}

static void pocket_squeeze_of_both_buttons_stays_locked(void) {
    wake_lock_t wl = {0};
    wake_lock_begin(&wl, WAKE_LOCK_BTN_A_Msk, false);
    // B also gets pressed while A stays held: must remain locked.
    assert(wake_lock_on_button_event(&wl, WAKE_LOCK_BTN_B_Msk, true, WAKE_LOCK_BTN_A_Msk | WAKE_LOCK_BTN_B_Msk));
    assert(wake_lock_is_locked(&wl));
    assert(!wake_lock_take_button_unlock(&wl));
}

static void held_button_release_after_timeout_sleeps_immediately(void) {
    wake_lock_t wl = {0};
    wake_lock_begin(&wl, 0, true);
    assert(wake_lock_is_locked(&wl));
    assert(wake_lock_should_sleep_now(&wl));
    assert(wake_lock_on_button_event(&wl, WAKE_LOCK_BTN_A_Msk, true, WAKE_LOCK_BTN_A_Msk));
    assert(wake_lock_should_sleep_now(&wl));
}

static void rolling_from_a_to_b_after_a_releases_unlocks(void) {
    wake_lock_t wl = {0};
    wake_lock_begin(&wl, WAKE_LOCK_BTN_A_Msk, false);
    // B pressed while A is still down -> still locked.
    assert(wake_lock_on_button_event(&wl, WAKE_LOCK_BTN_B_Msk, true, WAKE_LOCK_BTN_A_Msk | WAKE_LOCK_BTN_B_Msk));
    assert(wake_lock_is_locked(&wl));
    // A released while B is held -> second press on B unlocks.
    assert(wake_lock_on_button_event(&wl, WAKE_LOCK_BTN_A_Msk, false, WAKE_LOCK_BTN_B_Msk));
    assert(!wake_lock_is_locked(&wl));
    assert(wake_lock_take_button_unlock(&wl));
    assert(wake_lock_on_button_event(&wl, WAKE_LOCK_BTN_B_Msk, false, 0));
}

static void field_or_usb_unlocks_immediately(void) {
    wake_lock_t wl = {0};
    wake_lock_begin(&wl, WAKE_LOCK_BTN_A_Msk, false);
    assert(wake_lock_is_locked(&wl));
    wake_lock_unlock_immediate(&wl);
    assert(!wake_lock_is_locked(&wl));
    assert(!wake_lock_should_sleep_now(&wl));
    assert(!wake_lock_take_button_unlock(&wl));
    assert(!wake_lock_on_button_event(&wl, WAKE_LOCK_BTN_A_Msk, true, WAKE_LOCK_BTN_A_Msk));
}

int main(void) {
    double_press_same_button_unlocks_and_consumes_release();
    fast_tap_released_before_boot_unlocks_on_any_button();
    pocket_squeeze_of_both_buttons_stays_locked();
    held_button_release_after_timeout_sleeps_immediately();
    rolling_from_a_to_b_after_a_releases_unlocks();
    field_or_usb_unlocks_immediately();
    puts("PASS: button wake lock state machine");
    return 0;
}
