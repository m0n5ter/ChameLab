#ifndef LED_BRIGHTNESS_H
#define LED_BRIGHTNESS_H

#include <stdbool.h>
#include <stdint.h>

#define LED_BRIGHTNESS_MAX       100u
#define LED_BRIGHTNESS_SCALE_MAX 10000u
#define LED_ANIM_SCALE_MAX       1000u

/**
 * Convert perceptual brightness percentage (0..100) to linear duty scale
 * (0..10000) using the CIE 1931 lightness curve.
 */
uint16_t led_brightness_to_scale(uint8_t percent);

/**
 * Convert an animation fade level (0..max_level) to a linear animation scale
 * (0..1000) using the same CIE 1931 perceptual curve.
 */
uint16_t led_brightness_anim_scale(uint8_t level, uint8_t max_level);

/**
 * Returns true when the RGB pins can be driven directly as GPIO (either fully
 * off, or full brightness with a pure primary mix). Writes the active state
 * (true = LED channel on, false = off) to r_on/g_on/b_on.
 */
bool led_brightness_can_drive_gpio(
    uint32_t color,
    uint8_t brightness_percent,
    uint16_t anim_scale,
    bool *r_on,
    bool *g_on,
    bool *b_on);

/**
 * Compute per-channel PWM duty values (0..pwm_top) for a 0xRRGGBB color scaled
 * by the perceptual brightness percentage (0..100) and optional animation scale
 * (0..1000).
 */
void led_brightness_compute_rgb_duty(
    uint32_t color,
    uint8_t brightness_percent,
    uint16_t anim_scale,
    uint16_t pwm_top,
    uint16_t *r_out,
    uint16_t *g_out,
    uint16_t *b_out);

#endif
