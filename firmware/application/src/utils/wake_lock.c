#include "wake_lock.h"

void wake_lock_begin(wake_lock_t *wl, uint8_t btn_mask, bool prev_held) {
    wl->initial_mask = btn_mask;
    wl->consume_release_mask = 0;

    if (prev_held && btn_mask == 0) {
        wl->state = WAKE_LOCK_SLEEP_NOW;
    } else if (btn_mask != 0) {
        wl->state = WAKE_LOCK_WAIT_RELEASE;
    } else {
        wl->state = WAKE_LOCK_WAIT_SECOND_PRESS;
    }
}

void wake_lock_unlock_immediate(wake_lock_t *wl) {
    wl->state = WAKE_LOCK_INACTIVE;
    wl->initial_mask = 0;
    wl->consume_release_mask = 0;
}

bool wake_lock_on_button_event(wake_lock_t *wl, uint8_t btn_bit, bool pressed, uint8_t all_btns_mask) {
    switch (wl->state) {
        case WAKE_LOCK_INACTIVE:
            if ((wl->consume_release_mask & btn_bit) != 0) {
                wl->consume_release_mask &= (uint8_t)~btn_bit;
                return !pressed;
            }
            return false;

        case WAKE_LOCK_SLEEP_NOW:
            return true;

        case WAKE_LOCK_WAIT_RELEASE:
            if ((all_btns_mask & wl->initial_mask) == 0) {
                if (all_btns_mask != 0) {
                    wl->state = WAKE_LOCK_UNLOCKED_BY_BUTTON;
                    wl->consume_release_mask = all_btns_mask;
                } else {
                    wl->state = WAKE_LOCK_WAIT_SECOND_PRESS;
                }
            }
            return true;

        case WAKE_LOCK_WAIT_SECOND_PRESS:
            if (pressed) {
                wl->state = WAKE_LOCK_UNLOCKED_BY_BUTTON;
                wl->consume_release_mask = (uint8_t)(all_btns_mask | btn_bit);
            }
            return true;

        case WAKE_LOCK_UNLOCKED_BY_BUTTON:
            if (!pressed) {
                wl->consume_release_mask &= (uint8_t)~btn_bit;
            }
            return true;
    }

    return false;
}

bool wake_lock_is_locked(const wake_lock_t *wl) {
    return wl->state == WAKE_LOCK_SLEEP_NOW ||
           wl->state == WAKE_LOCK_WAIT_RELEASE ||
           wl->state == WAKE_LOCK_WAIT_SECOND_PRESS;
}

bool wake_lock_should_sleep_now(const wake_lock_t *wl) {
    return wl->state == WAKE_LOCK_SLEEP_NOW;
}

bool wake_lock_take_button_unlock(wake_lock_t *wl) {
    if (wl->state != WAKE_LOCK_UNLOCKED_BY_BUTTON) {
        return false;
    }
    wl->state = WAKE_LOCK_INACTIVE;
    wl->initial_mask = 0;
    return true;
}
