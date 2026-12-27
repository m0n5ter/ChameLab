#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>

#include "led_brightness.h"

static void test_curve_endpoints_and_monotonicity(void) {
    assert(led_brightness_to_scale(0) == 0);
    assert(led_brightness_to_scale(1) == 11);
    assert(led_brightness_to_scale(50) == 1842);
    assert(led_brightness_to_scale(100) == LED_BRIGHTNESS_SCALE_MAX);
    assert(led_brightness_to_scale(200) == LED_BRIGHTNESS_SCALE_MAX);

    uint16_t prev = 0;
    for (uint8_t p = 1; p <= 100; p++) {
        uint16_t cur = led_brightness_to_scale(p);
        assert(cur > prev);
        prev = cur;
    }

    // Every integer step 1..100 must yield a distinct non-zero duty at top=1000.
    uint16_t prev_duty = 0;
    for (uint8_t p = 1; p <= 100; p++) {
        uint16_t r, g, b;
        led_brightness_compute_rgb_duty(0xFF0000u, p, LED_ANIM_SCALE_MAX, 1000u, &r, &g, &b);
        assert(r > prev_duty);
        assert(g == 0 && b == 0);
        prev_duty = r;
    }
    assert(prev_duty == 1000u);
}

static void test_gpio_fast_paths(void) {
    bool r = true, g = true, b = true;

    // 0% brightness always drives GPIO off.
    assert(led_brightness_can_drive_gpio(0xFFFFFFu, 0, LED_ANIM_SCALE_MAX, &r, &g, &b));
    assert(!r && !g && !b);

    // 0 animation scale always drives GPIO off.
    assert(led_brightness_can_drive_gpio(0xFF0000u, 100, 0, &r, &g, &b));
    assert(!r && !g && !b);

    // 100% brightness + primary mix uses GPIO directly.
    assert(led_brightness_can_drive_gpio(0xFF00FFu, 100, LED_ANIM_SCALE_MAX, &r, &g, &b));
    assert(r && !g && b);

    // Any intermediate brightness requires PWM even for primary colors.
    assert(!led_brightness_can_drive_gpio(0xFF0000u, 50, LED_ANIM_SCALE_MAX, &r, &g, &b));

    // Any intermediate animation scale requires PWM even at 100% brightness.
    assert(!led_brightness_can_drive_gpio(0x00FF00u, 100, 500, &r, &g, &b));

    // Custom mixed RGB requires PWM even at 100% brightness.
    assert(!led_brightness_can_drive_gpio(0xFF8000u, 100, LED_ANIM_SCALE_MAX, &r, &g, &b));
}

static void test_rgb_scaling_and_visibility_floor(void) {
    uint16_t r, g, b;

    // Zero brightness gives all zeroes.
    led_brightness_compute_rgb_duty(0xFFFFFFu, 0, LED_ANIM_SCALE_MAX, 1000u, &r, &g, &b);
    assert(r == 0 && g == 0 && b == 0);

    // 50% brightness on cyan gives 184/1000 on G and B.
    led_brightness_compute_rgb_duty(0x00FFFFu, 50, LED_ANIM_SCALE_MAX, 1000u, &r, &g, &b);
    assert(r == 0 && g == 184 && b == 184);

    // 50% animation scale halves the effective duty.
    led_brightness_compute_rgb_duty(0x00FFFFu, 50, 500, 1000u, &r, &g, &b);
    assert(r == 0 && g == 92 && b == 92);

    // Very dim custom color at 1% brightness keeps dominant channel(s) at 1 tick.
    led_brightness_compute_rgb_duty(0x201020u, 1, LED_ANIM_SCALE_MAX, 1000u, &r, &g, &b);
    assert(r == 1 && g == 0 && b == 1);

    // Animation scale mapping bounds.
    assert(led_brightness_anim_scale(0, 99) == 0);
    assert(led_brightness_anim_scale(99, 99) == LED_ANIM_SCALE_MAX);
    uint16_t mid = led_brightness_anim_scale(50, 99);
    assert(mid > 150 && mid < 250);
}

int main(void) {
    test_curve_endpoints_and_monotonicity();
    test_gpio_fast_paths();
    test_rgb_scaling_and_visibility_floor();
    printf("test_led_brightness: all tests passed\n");
    return 0;
}
