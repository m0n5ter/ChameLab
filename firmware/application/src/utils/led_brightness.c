#include "led_brightness.h"

#include <math.h>

#define LED_RGB_GAMMA 2.2f

// CIE 1931 perceptual lightness (L* = 0..100) mapped to relative luminance
// Y * 10000: linear toe for L* <= 8 (L* / 903.3) and cubic power law above
// (((L* + 16) / 116)^3). Every integer percent 0..100 yields a distinct,
// monotonically increasing PWM duty at 1000-tick resolution.
static const uint16_t m_cie1931_scale[LED_BRIGHTNESS_MAX + 1u] = {
    0, 11, 22, 33, 44, 55, 66, 77, 89, 100,
    113, 126, 141, 156, 173, 191, 210, 230, 252, 275,
    299, 325, 352, 380, 410, 442, 475, 509, 546, 584,
    624, 665, 709, 754, 801, 850, 901, 954, 1009, 1066,
    1125, 1186, 1250, 1316, 1384, 1454, 1527, 1602, 1679, 1759,
    1842, 1927, 2014, 2105, 2197, 2293, 2391, 2492, 2596, 2703,
    2812, 2925, 3040, 3159, 3280, 3405, 3532, 3663, 3797, 3934,
    4075, 4219, 4366, 4516, 4670, 4828, 4989, 5153, 5321, 5493,
    5668, 5847, 6030, 6216, 6407, 6601, 6799, 7001, 7207, 7416,
    7630, 7848, 8070, 8297, 8527, 8762, 9001, 9244, 9492, 9744,
    10000
};

uint16_t led_brightness_to_scale(uint8_t percent) {
    if (percent > LED_BRIGHTNESS_MAX) {
        percent = LED_BRIGHTNESS_MAX;
    }
    return m_cie1931_scale[percent];
}

uint16_t led_brightness_anim_scale(uint8_t level, uint8_t max_level) {
    if (max_level == 0u || level == 0u) {
        return 0u;
    }
    if (level >= max_level) {
        return LED_ANIM_SCALE_MAX;
    }
    uint8_t pct = (uint8_t)(((uint32_t)level * LED_BRIGHTNESS_MAX + (max_level / 2u)) / max_level);
    uint16_t scale = (uint16_t)((m_cie1931_scale[pct] + 5u) / 10u);
    return scale > LED_ANIM_SCALE_MAX ? LED_ANIM_SCALE_MAX : scale;
}

bool led_brightness_can_drive_gpio(
    uint32_t color,
    uint8_t brightness_percent,
    uint16_t anim_scale,
    bool *r_on,
    bool *g_on,
    bool *b_on) {
    color &= 0xFFFFFFu;
    uint8_t r = (uint8_t)(color >> 16);
    uint8_t g = (uint8_t)(color >> 8);
    uint8_t b = (uint8_t)color;

    if (brightness_percent == 0u || anim_scale == 0u || color == 0u) {
        *r_on = false;
        *g_on = false;
        *b_on = false;
        return true;
    }

    if (brightness_percent >= LED_BRIGHTNESS_MAX && anim_scale >= LED_ANIM_SCALE_MAX &&
            (r == 0u || r == 0xFFu) && (g == 0u || g == 0xFFu) && (b == 0u || b == 0xFFu)) {
        *r_on = (r != 0u);
        *g_on = (g != 0u);
        *b_on = (b != 0u);
        return true;
    }

    return false;
}

static uint16_t channel_duty(uint8_t level, uint16_t b_scale, uint16_t anim_scale, uint16_t pwm_top) {
    if (level == 0u || b_scale == 0u || anim_scale == 0u || pwm_top == 0u) {
        return 0u;
    }
    if (level == 0xFFu) {
        // Integer fast path for primary colors (also safe and fast in IRQ context).
        uint64_t num = (uint64_t)b_scale * anim_scale * pwm_top + 5000000ull;
        uint32_t duty = (uint32_t)(num / 10000000ull);
        return duty > pwm_top ? pwm_top : (uint16_t)duty;
    }
    float norm = powf((float)level / 255.0f, LED_RGB_GAMMA);
    float scaled = norm * ((float)b_scale / (float)LED_BRIGHTNESS_SCALE_MAX) *
                   ((float)anim_scale / (float)LED_ANIM_SCALE_MAX);
    if (scaled > 1.0f) {
        scaled = 1.0f;
    }
    uint32_t duty = (uint32_t)(scaled * (float)pwm_top + 0.5f);
    return duty > pwm_top ? pwm_top : (uint16_t)duty;
}

void led_brightness_compute_rgb_duty(
    uint32_t color,
    uint8_t brightness_percent,
    uint16_t anim_scale,
    uint16_t pwm_top,
    uint16_t *r_out,
    uint16_t *g_out,
    uint16_t *b_out) {
    color &= 0xFFFFFFu;
    if (anim_scale > LED_ANIM_SCALE_MAX) {
        anim_scale = LED_ANIM_SCALE_MAX;
    }
    uint16_t b_scale = led_brightness_to_scale(brightness_percent);
    if (b_scale == 0u || anim_scale == 0u || color == 0u || pwm_top == 0u) {
        *r_out = 0u;
        *g_out = 0u;
        *b_out = 0u;
        return;
    }

    uint8_t r = (uint8_t)(color >> 16);
    uint8_t g = (uint8_t)(color >> 8);
    uint8_t b = (uint8_t)color;

    uint16_t dr = channel_duty(r, b_scale, anim_scale, pwm_top);
    uint16_t dg = channel_duty(g, b_scale, anim_scale, pwm_top);
    uint16_t db = channel_duty(b, b_scale, anim_scale, pwm_top);

    // Keep any non-black color faintly visible when both brightness and animation are non-zero.
    if (dr == 0u && dg == 0u && db == 0u) {
        uint8_t max_c = r;
        if (g > max_c) max_c = g;
        if (b > max_c) max_c = b;
        if (r == max_c) dr = 1u;
        if (g == max_c) dg = 1u;
        if (b == max_c) db = 1u;
    }

    *r_out = dr;
    *g_out = dg;
    *b_out = db;
}
