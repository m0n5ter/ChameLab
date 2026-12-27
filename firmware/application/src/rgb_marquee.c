#include <stdlib.h>
#include "app_util_platform.h"
#include "nrf_gpio.h"
#include "hw_connect.h"
#include "bsp_delay.h"
#include "rgb_marquee.h"
#include "bsp_time.h"
#include "led_brightness.h"
#include "nfc_14a.h"
#include "settings.h"
#include "tag_emulation.h"


#define NRF_LOG_MODULE_NAME rgb
#include "nrf_log.h"
#include "nrf_log_ctrl.h"
#include "nrf_log_default_backends.h"
NRF_LOG_MODULE_REGISTER();


#define PWM_MAX 1000 // PWM Maximum
// The RGB lines run at 16 MHz / 1000 = 16 kHz, an exact multiple of the 1 kHz slot LED PWM, so the two don't beat
#define RGB_PWM_TOP 1000
#define RGB_COLOR_UNKNOWN 0xFFFFFFFFu
#define RGB_BRIGHTNESS_UNKNOWN 0xFFu
#define LIGHT_LEVEL_MAX 99u // The maximum value of animation fade level
static nrf_drv_pwm_t pwm0_ins = NRF_DRV_PWM_INSTANCE(1);
nrf_pwm_values_individual_t pwm_sequ_val; // PWM control 4 channels in the independent mode
nrf_pwm_sequence_t const seq = { //Configure the structure of PWM output
    .values.p_individual = &pwm_sequ_val,
    .length          = 4,
    .repeats         = 0,
    .end_delay       = 0
};
nrf_drv_pwm_config_t pwm_config = {//PWM configuration structure
    .irq_priority = APP_IRQ_PRIORITY_LOWEST,
    .base_clock = NRF_PWM_CLK_1MHz,
    .count_mode = NRF_PWM_MODE_UP,
    .top_value = PWM_MAX,
    .load_mode = NRF_PWM_LOAD_INDIVIDUAL, // 4 channels for four values
    .step_mode = NRF_PWM_STEP_AUTO
};
static nrf_drv_pwm_t m_rgb_pwm = NRF_DRV_PWM_INSTANCE(2);
static nrf_pwm_values_individual_t m_rgb_pwm_values;
static nrf_pwm_sequence_t const m_rgb_pwm_seq = {
    .values.p_individual = &m_rgb_pwm_values,
    .length          = NRF_PWM_VALUES_LENGTH(m_rgb_pwm_values),
    .repeats         = 0,
    .end_delay       = 0
};
// Set from interrupts too: set_slot_light_color() is called when a reader field shows up
static volatile bool m_rgb_pwm_running = false;
static volatile uint32_t m_rgb_color = RGB_COLOR_UNKNOWN;
static volatile uint8_t m_rgb_brightness = RGB_BRIGHTNESS_UNKNOWN;
static volatile uint16_t m_rgb_anim_scale = LED_ANIM_SCALE_MAX;
static volatile bool m_slot_indicator_shown = false;
static autotimer *timer;
static uint8_t rgb_marquee_usb_idle_step = 0;
static uint8_t rgb_marquee_usb_idle_color = RGB_RED;
static uint8_t rgb_marquee_usb_open_step = 0;
extern bool g_usb_led_marquee_enable;


static uint32_t rgb_type_to_hex(chameleon_rgb_type_t color) {
    switch (color) {
        case RGB_RED:     return RGB_HEX_RED;
        case RGB_GREEN:   return RGB_HEX_GREEN;
        case RGB_BLUE:    return RGB_HEX_BLUE;
        case RGB_MAGENTA: return RGB_HEX_MAGENTA;
        case RGB_YELLOW:  return RGB_HEX_YELLOW;
        case RGB_CYAN:    return RGB_HEX_CYAN;
        case RGB_WHITE:   return RGB_HEX_WHITE;
        default:          return 0u;
    }
}

// Keep card cycling and HF clock updates responsive while wake-up animations run.
static void rgb_marquee_delay_ms(uint16_t ms) {
    while (ms > 0) {
        uint16_t slice = ms > 10u ? 10u : ms;
        bsp_delay_ms(slice);
        ms -= slice;
        nfc_tag_14a_process();
        tag_emulation_cycle_process();
    }
}

static void clear_all_slot_leds(void) {
    uint32_t *led_pins = hw_get_led_array();
    for (uint8_t i = 0; i < RGB_LIST_NUM; i++) {
        nrf_gpio_pin_clear(led_pins[i]);
    }
}

void rgb_marquee_init(void) {
    timer = bsp_obtain_timer(0);
}

void rgb_marquee_stop(void) {
    nrfx_pwm_stop(&pwm0_ins, true);
    nrfx_pwm_uninit(&pwm0_ins);//turn off pwm output
    if (rgb_marquee_usb_idle_step != 0) {
        uint32_t *led_array = hw_get_led_array();
        for (uint8_t i = 2; i <= 5 && i < RGB_LIST_NUM; i++) {
            nrf_gpio_pin_clear(led_array[i]);
        }
    }
    rgb_marquee_usb_idle_step = 0;
    rgb_marquee_usb_open_step = 0;
}

// reset RGB state machines to force a refresh of the LED color
void rgb_marquee_reset(void) {
    rgb_marquee_usb_idle_step = 0;
    rgb_marquee_usb_open_step = 0;
}

static void hw_rgb_pwm_release_locked(void) {
    if (m_rgb_pwm_running) {
        m_rgb_pwm_running = false;
        nrfx_pwm_uninit(&m_rgb_pwm);  // the pins go back to their GPIO output level
    }
}

void hw_rgb_pwm_release(void) {
    CRITICAL_REGION_ENTER();
    m_slot_indicator_shown = false;
    m_rgb_color = RGB_COLOR_UNKNOWN;
    m_rgb_brightness = RGB_BRIGHTNESS_UNKNOWN;
    m_rgb_anim_scale = LED_ANIM_SCALE_MAX;
    hw_rgb_pwm_release_locked();
    CRITICAL_REGION_EXIT();
}

static void rgb_apply_scaled(uint32_t color, uint16_t anim_scale) {
    color &= 0xFFFFFFu;
    if (anim_scale > LED_ANIM_SCALE_MAX) {
        anim_scale = LED_ANIM_SCALE_MAX;
    }
    uint8_t brightness = settings_get_led_brightness();

    bool init_failed = false;
    CRITICAL_REGION_ENTER();
    if (color != m_rgb_color || brightness != m_rgb_brightness || anim_scale != m_rgb_anim_scale) {
        bool r_on = false;
        bool g_on = false;
        bool b_on = false;
        if (led_brightness_can_drive_gpio(color, brightness, anim_scale, &r_on, &g_on, &b_on)) {
            // Off or full-brightness primary mixes don't need PWM2; drive GPIO directly
            hw_rgb_pwm_release_locked();
            nrf_gpio_pin_write(LED_R, !r_on);
            nrf_gpio_pin_write(LED_G, !g_on);
            nrf_gpio_pin_write(LED_B, !b_on);
            m_rgb_color = color;
            m_rgb_brightness = brightness;
            m_rgb_anim_scale = anim_scale;
        } else {
            uint16_t dr = 0;
            uint16_t dg = 0;
            uint16_t db = 0;
            led_brightness_compute_rgb_duty(color, brightness, anim_scale, RGB_PWM_TOP, &dr, &dg, &db);

            // A looping sequence is re-read every period, so a running PWM just picks up the new values
            m_rgb_pwm_values.channel_0 = dr;
            m_rgb_pwm_values.channel_1 = dg;
            m_rgb_pwm_values.channel_2 = db;
            m_rgb_pwm_values.channel_3 = 0;
            if (!m_rgb_pwm_running) {
                nrf_drv_pwm_config_t config = {
                    .output_pins = {
                        LED_R | NRF_DRV_PWM_PIN_INVERTED,
                        LED_G | NRF_DRV_PWM_PIN_INVERTED,
                        LED_B | NRF_DRV_PWM_PIN_INVERTED,
                        NRF_DRV_PWM_PIN_NOT_USED,
                    },
                    .irq_priority = APP_IRQ_PRIORITY_LOWEST,
                    .base_clock = NRF_PWM_CLK_16MHz,
                    .count_mode = NRF_PWM_MODE_UP,
                    .top_value = RGB_PWM_TOP,
                    .load_mode = NRF_PWM_LOAD_INDIVIDUAL,
                    .step_mode = NRF_PWM_STEP_AUTO
                };
                if (nrf_drv_pwm_init(&m_rgb_pwm, &config, NULL) != NRF_SUCCESS) {
                    init_failed = true;
                } else {
                    nrf_drv_pwm_simple_playback(&m_rgb_pwm, &m_rgb_pwm_seq, 1, NRF_DRV_PWM_FLAG_LOOP);
                    m_rgb_pwm_running = true;
                }
            }
            if (!init_failed) {
                m_rgb_color = color;
                m_rgb_brightness = brightness;
                m_rgb_anim_scale = anim_scale;
            }
        }
    }
    CRITICAL_REGION_EXIT();
    if (init_failed) {
        NRF_LOG_ERROR("RGB PWM init failed");
    }
}

void set_slot_light_rgb(uint32_t color) {
    m_slot_indicator_shown = false;
    rgb_apply_scaled(color, LED_ANIM_SCALE_MAX);
}

void set_slot_light_color(chameleon_rgb_type_t color) {
    set_slot_light_rgb(rgb_type_to_hex(color));
}

void rgb_slot_indicator_show(uint32_t color) {
    rgb_apply_scaled(color, LED_ANIM_SCALE_MAX);
    m_slot_indicator_shown = true;
}

bool rgb_slot_indicator_is_shown(void) {
    return m_slot_indicator_shown;
}

void rgb_marquee_refresh_brightness(void) {
    uint32_t color = m_rgb_color;
    uint16_t anim_scale = m_rgb_anim_scale;
    if (color != RGB_COLOR_UNKNOWN) {
        rgb_apply_scaled(color, anim_scale);
    }
}

// 4 Lights and the level of brightness levels (no return)
//color 0xRRGGBB
void rgb_marquee_usb_open_sweep(uint32_t color, uint8_t dir) {
    static uint8_t startled = 0;
    static uint8_t setled = 0;
    uint32_t *led_pins_arr;

    if (!rgb_marquee_is_enabled() || settings_get_led_brightness() == 0u) {
        if (rgb_marquee_usb_open_step != 0) {
            startled = 0;
            setled = 0;
            rgb_marquee_stop();
        }
        if (settings_get_led_brightness() == 0u) {
            set_slot_light_rgb(color);
        }
        return;
    }

    //Processing direction
    if (dir == 0) {
        led_pins_arr = hw_get_led_array();
    } else {
        led_pins_arr = hw_get_led_reversal_array();
    }

    if (rgb_marquee_usb_open_step == 0) {
        clear_all_slot_leds();
        //Adjust the color
        set_slot_light_rgb(color);
        pwm_sequ_val.channel_0 = 1;
        pwm_sequ_val.channel_1 = 1;
        pwm_sequ_val.channel_2 = 1;
        pwm_sequ_val.channel_3 = 1;
        bsp_set_timer(timer, 0);
        rgb_marquee_usb_open_step = 1;

        // Reset the state of the light when the USB is turned on to open the communication
        rgb_marquee_usb_idle_step = 0;
    }

    if (rgb_marquee_usb_open_step == 1) {
        set_slot_light_rgb(color);
        setled = startled;
        for (uint8_t i = 0; i < 4; i++) {
            pwm_config.output_pins[i] = led_pins_arr[setled];
            setled++;
            if (setled > 7)setled = 0;
        }
        startled++;
        if (startled > 7)startled = 0;
        nrfx_pwm_uninit(&pwm0_ins);
        nrf_drv_pwm_init(&pwm0_ins, &pwm_config, NULL);
        nrf_drv_pwm_simple_playback(&pwm0_ins, &seq, 1, NRF_DRV_PWM_FLAG_LOOP);

        bsp_set_timer(timer, 0);
        rgb_marquee_usb_open_step = 2;
    }

    if (rgb_marquee_usb_open_step == 2) {
        if (!(NO_TIMEOUT_1MS(timer, 80))) {
            rgb_marquee_usb_open_step = 1;
        }
    }
}

void rgb_marquee_usb_open_symmetric(uint32_t color) {
    static uint8_t startled = 0;
    static uint8_t setled = 0;
    uint32_t *led_pins_arr = hw_get_led_array();

    if (!rgb_marquee_is_enabled() || settings_get_led_brightness() == 0u) {
        if (rgb_marquee_usb_open_step != 0) {
            startled = 0;
            setled = 0;
            rgb_marquee_stop();
        }
        if (settings_get_led_brightness() == 0u) {
            set_slot_light_rgb(color);
        }
        return;
    }

    if (rgb_marquee_usb_open_step == 0) {
        clear_all_slot_leds();
        //Adjust the color
        set_slot_light_rgb(color);
        pwm_sequ_val.channel_0 = 1;
        pwm_sequ_val.channel_1 = 1;
        pwm_sequ_val.channel_2 = 1;
        pwm_sequ_val.channel_3 = 1;
        bsp_set_timer(timer, 0);
        rgb_marquee_usb_open_step = 1;

        // Reset the state of the light when the USB is turned on to open the communication
        rgb_marquee_usb_idle_step = 0;
    }

    if (rgb_marquee_usb_open_step == 1) {
        set_slot_light_rgb(color);
        setled = startled < 4 ? startled : (4 - (startled - 3));
        pwm_config.output_pins[0] = led_pins_arr[setled];
        pwm_config.output_pins[1] = led_pins_arr[7 - setled];
        pwm_config.output_pins[2] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[3] = NRF_DRV_PWM_PIN_NOT_USED;
        startled++;
        if (startled > 7)startled = 0;
        nrfx_pwm_uninit(&pwm0_ins);
        nrf_drv_pwm_init(&pwm0_ins, &pwm_config, NULL);
        nrf_drv_pwm_simple_playback(&pwm0_ins, &seq, 1, NRF_DRV_PWM_FLAG_LOOP);

        bsp_set_timer(timer, 0);
        rgb_marquee_usb_open_step = 2;
    }

    if (rgb_marquee_usb_open_step == 2) {
        if (!(NO_TIMEOUT_1MS(timer, 100))) {
            rgb_marquee_usb_open_step = 1;
        }
    }
}

// 4 Lights Dragon Tail horizontal movement cycle (not returning), including the disappearance of the tail and the head of the head slowly
//dir 0-from 1 card slot to 8 card slot, 1-from 8 card slot to 1 card slot (Direction, the end point is determined by the END parameter)
//end To scan the number of lamps, decide the final animation area with the direction
void rgb_marquee_sweep_to(uint32_t color, uint8_t dir, uint8_t end) {
    if (settings_get_led_brightness() == 0u) {
        set_slot_light_rgb(color);
        return;
    }

    uint8_t startled = 0;
    uint8_t setled = 0;
    uint8_t leds2turnon = 0;
    uint8_t i = 0;
    uint32_t *led_pins_arr;
    //Processing direction
    if (dir == 0) {
        led_pins_arr = hw_get_led_array();
    } else {
        led_pins_arr = hw_get_led_reversal_array();
    }

    //Adjust the color
    set_slot_light_rgb(color);
    pwm_sequ_val.channel_3 = 1; //Brightest
    pwm_sequ_val.channel_2 = 600;
    pwm_sequ_val.channel_1 = 880;
    pwm_sequ_val.channel_0 = 980; // The darkest
    while (1) {
        //Close all channels
        pwm_config.output_pins[0] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[1] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[2] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[3] = NRF_DRV_PWM_PIN_NOT_USED;

        setled = startled;
        if (setled < 3) { //During the positive period, only the first few LEDs can be on during 0, 1, 2
            //First determine that you can light a few lights
            leds2turnon = setled + 1; //1,2,3
            //Then set the PWM output channel
            for (i = 0; i < leds2turnon; i++) {
                pwm_config.output_pins[3 - i] = led_pins_arr[setled - i];
            }
        } else if (setled <= 7) { //During the positive period, it can light up 4 LEDs when it is greater than 4 less than 4
            // Set the PWM output channel
            for (i = 0; i < 4; i++) {
                pwm_config.output_pins[3 - i] = led_pins_arr[setled];
                setled--;
            }
        } else if (setled > 7 && setled <= 10) { // During the positive period, only a few LEDs can be lit at 8.9.10
            //First determine that you can light a few lights
            leds2turnon = 11 - setled;
            //Then set the PWM output channel
            for (i = 0; i < leds2turnon; i++) {
                pwm_config.output_pins[i] = led_pins_arr[setled - 3 + i];
            }

        } else { //During the positive period, reach 11
            //
        }
        //Process stop condition
        if (startled >= end) {
            //Calculation needs to hide a few lights
            leds2turnon = startled - end;
            //Hidden all those who go out
            for (i = 0; i < leds2turnon; i++) {
                pwm_config.output_pins[3 - i] = NRF_DRV_PWM_PIN_NOT_USED;
            }
            //Re -setting the specified position is the brightest
            if (end <= 7) {
                pwm_config.output_pins[3] = led_pins_arr[end];
            }

        }
        nrfx_pwm_uninit(&pwm0_ins);
        nrf_drv_pwm_init(&pwm0_ins, &pwm_config, NULL);
        nrf_drv_pwm_simple_playback(&pwm0_ins, &seq, 1, NRF_DRV_PWM_FLAG_LOOP);
        rgb_marquee_delay_ms(40);
        startled++;
        if (startled - end >= 4)break;
        if (startled > 11)break;
    }
}

//Switch card slot animation
//led_up The LED to be lit
//color_led_up The color of the lit LED 0xRRGGBB
//led_down LED to be extinguished
//color_led_down The color of the LED to be extinguished 0xRRGGBB
void rgb_marquee_slot_switch(uint8_t led_down, uint32_t color_led_down, uint8_t led_up, uint32_t color_led_up) {
    if (settings_get_led_brightness() == 0u) {
        set_slot_light_rgb(color_led_up);
        return;
    }

    uint32_t *led_pins = hw_get_led_array();
    nrfx_pwm_uninit(&pwm0_ins);
    clear_all_slot_leds();

    if (led_down <= 7u) {
        m_slot_indicator_shown = false;
        nrf_gpio_pin_set(led_pins[led_down]);
        for (int16_t light_level = LIGHT_LEVEL_MAX; light_level >= 0; light_level--) {
            rgb_apply_scaled(color_led_down, led_brightness_anim_scale((uint8_t)light_level, LIGHT_LEVEL_MAX));
            bsp_delay_us(2200);
        }
        nrf_gpio_pin_clear(led_pins[led_down]);
    }

    if (led_up <= 7u) {
        m_slot_indicator_shown = false;
        nrf_gpio_pin_set(led_pins[led_up]);
        for (uint16_t light_level = 0; light_level <= LIGHT_LEVEL_MAX; light_level++) {
            rgb_apply_scaled(color_led_up, led_brightness_anim_scale((uint8_t)light_level, LIGHT_LEVEL_MAX));
            bsp_delay_us(2200);
        }
    }
}

// 4 Light Tail horizontal movement cycle (not returning), does not include the disappearance of the tail, but includes the head of the head (for the type of playback type animation)
//dir 0-from 1 card slot to 8 card slot, 1-from 8 card slot to 1 card slot (Direction, the end point is determined by the END parameter)
//end To scan the number of lamps, decide the final animation area with the direction
//start_light stop_light 0-99 Indicate gradient brightness
void rgb_marquee_sweep_fade(uint32_t color, uint8_t dir, uint8_t end, uint8_t start_light, uint8_t stop_light) {
    if (settings_get_led_brightness() == 0u) {
        set_slot_light_rgb(color);
        return;
    }

    uint8_t startled = 0;
    uint8_t setled = 0;
    uint8_t leds2turnon = 0;
    uint8_t i = 0;
    uint32_t *led_pins_arr;
    //Processing direction
    if (dir == 0) {
        led_pins_arr = hw_get_led_array();
    } else {
        led_pins_arr = hw_get_led_reversal_array();
    }

    m_slot_indicator_shown = false;
    pwm_sequ_val.channel_3 = 1; //Brightest
    pwm_sequ_val.channel_2 = 600;
    pwm_sequ_val.channel_1 = 880;
    pwm_sequ_val.channel_0 = 980; // The darkest

    while (1) {
        // Fade the whole dragon tail smoothly via the 16 kHz RGB PWM while PWM1 holds relative tail weights
        double light_cnd = end > 0
            ? (((double)stop_light - (double)start_light) / end) * startled + start_light
            : (double)stop_light;
        if (light_cnd < 0.0) light_cnd = 0.0;
        if (light_cnd > (double)LIGHT_LEVEL_MAX) light_cnd = (double)LIGHT_LEVEL_MAX;
        rgb_apply_scaled(color, led_brightness_anim_scale((uint8_t)(light_cnd + 0.5), LIGHT_LEVEL_MAX));

        //Close all channels
        pwm_config.output_pins[0] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[1] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[2] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[3] = NRF_DRV_PWM_PIN_NOT_USED;

        setled = startled;
        if (setled < 3) { //During the positive period, only the first few LEDs can be on during 0, 1, 2
            //First determine that you can light a few lights
            leds2turnon = setled + 1; //1,2,3
            //Then set the PWM output channel
            for (i = 0; i < leds2turnon; i++) {
                pwm_config.output_pins[3 - i] = led_pins_arr[setled - i];
            }
        } else if (setled <= 7) { //During the positive period, it can light up 4 LEDs when it is greater than 4 less than 4
            //Set the PWM output channel
            for (i = 0; i < 4; i++) {
                pwm_config.output_pins[3 - i] = led_pins_arr[setled];
                setled--;
            }
        } else if (setled > 7 && setled <= 10) { // During the positive period, only a few LEDs can be lit at 8.9.10
            //First determine that you can light a few lights
            leds2turnon = 11 - setled;
            //Then set the PWM output channel
            for (i = 0; i < leds2turnon; i++) {
                pwm_config.output_pins[i] = led_pins_arr[setled - 3 + i];
            }

        } else { //During the positive period, reach 11
            //Nothing
        }
        //Process stop condition
        if (startled == end) {
            break;
        }
        nrfx_pwm_uninit(&pwm0_ins);
        nrf_drv_pwm_init(&pwm0_ins, &pwm_config, NULL);
        nrf_drv_pwm_simple_playback(&pwm0_ins, &seq, 1, NRF_DRV_PWM_FLAG_LOOP);
        bsp_delay_ms(50);
        startled++;
        if (startled - end >= 4)break;
        if (startled > 11)break;
    }
}

//Single light level movement
//color The color of the lit LED 0xRRGGBB
//start Start the lamp position
//stop Stop lamp position
void rgb_marquee_sweep_from_to(uint32_t color, uint8_t start, uint8_t stop) {
    if (settings_get_led_brightness() == 0u) {
        set_slot_light_rgb(color);
        return;
    }

    int8_t setled = start;
    uint32_t *led_pins = hw_get_led_array();
    //Set the brightness
    pwm_sequ_val.channel_3 = 0;
    pwm_sequ_val.channel_2 = 0;
    pwm_sequ_val.channel_1 = 0;
    pwm_sequ_val.channel_0 = 0;
    //Adjust the color
    set_slot_light_rgb(color);
    while (start < stop ? (setled < stop + 1) : (setled > (int8_t)stop - 1)) {
        //Close all channels
        pwm_config.output_pins[0] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[1] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[2] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[3] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[0] = led_pins[setled];
        nrfx_pwm_uninit(&pwm0_ins);
        nrf_drv_pwm_init(&pwm0_ins, &pwm_config, NULL);
        nrf_drv_pwm_simple_playback(&pwm0_ins, &seq, 1, NRF_DRV_PWM_FLAG_LOOP);
        bsp_delay_ms(50);
        setled = start < stop ? setled + 1 : setled - 1;
    }
}


// Charging / USB idle breathing animation on the 4 middle LEDs
void rgb_marquee_usb_idle(void) {
    uint32_t *led_array = hw_get_led_array();
    const uint16_t delay_time = 25;
    static uint8_t light_level = 0;

    if (!rgb_marquee_is_enabled() || settings_get_led_brightness() == 0u) {
        if (rgb_marquee_usb_idle_step != 0) {
            light_level = 0;
            rgb_marquee_stop();
        }
        if (settings_get_led_brightness() == 0u) {
            set_slot_light_rgb(rgb_type_to_hex(rgb_marquee_usb_idle_color));
        }
        return;
    }

    if (rgb_marquee_usb_idle_step == 0) {
        nrfx_pwm_uninit(&pwm0_ins);
        m_slot_indicator_shown = false;
        clear_all_slot_leds();
        for (uint8_t i = 2; i <= 5 && i < RGB_LIST_NUM; i++) {
            nrf_gpio_pin_set(led_array[i]);
        }
        light_level = 0;
        rgb_apply_scaled(rgb_type_to_hex(rgb_marquee_usb_idle_color), 0);
        bsp_set_timer(timer, 0);
        rgb_marquee_usb_idle_step = 1;

        // Reset the state of the lamp when the USB is not turned on
        rgb_marquee_usb_open_step = 0;
        return;
    }

    if (NO_TIMEOUT_1MS(timer, delay_time)) {
        return;
    }
    bsp_set_timer(timer, 0);

    uint32_t hex = rgb_type_to_hex(rgb_marquee_usb_idle_color);
    rgb_apply_scaled(hex, led_brightness_anim_scale(light_level, LIGHT_LEVEL_MAX));

    if (rgb_marquee_usb_idle_step == 1) {
        if (light_level < LIGHT_LEVEL_MAX) {
            light_level++;
        } else {
            rgb_marquee_usb_idle_step = 2;
        }
    } else {
        if (light_level > 0) {
            light_level--;
        } else {
            rgb_marquee_usb_idle_step = 0;
            uint8_t new_color = rand() % 6;
            for (; new_color == rgb_marquee_usb_idle_color; new_color = rand() % 6);
            rgb_marquee_usb_idle_color = new_color;
        }
    }
}

void rgb_marquee_symmetric_out(uint32_t color, uint8_t slot) {
    if (settings_get_led_brightness() == 0u) {
        set_slot_light_rgb(color);
        return;
    }

    uint32_t *led_pins = hw_get_led_array();

    //Adjust the color
    set_slot_light_rgb(color);
    pwm_sequ_val.channel_3 = 950;
    pwm_sequ_val.channel_2 = 770;
    pwm_sequ_val.channel_1 = 770;
    pwm_sequ_val.channel_0 = 950;

    const uint8_t half_leds = 4;
    const uint8_t slide_leds = 2;
    const uint8_t solid_leds = 6;
    for (uint8_t step = 0; step < slide_leds + solid_leds + half_leds + slide_leds; step++) {
        //Close all channels
        pwm_config.output_pins[0] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[1] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[2] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[3] = NRF_DRV_PWM_PIN_NOT_USED;
        for (uint8_t i = 0; i < RGB_LIST_NUM; i++) {
            nrf_gpio_pin_clear(led_pins[i]);
        }

        const uint8_t length = slide_leds + solid_leds + slide_leds;
        for (uint8_t offset = 0; offset < length; offset++) {
            if (step < offset || step >= (offset + half_leds)) continue;
            switch (offset) {
                case 0:
                case length - 1:
                    pwm_config.output_pins[0] = led_pins[3 - step + offset];
                    pwm_config.output_pins[3] = led_pins[4 + step - offset];
                    break;
                case 1:
                case length - 2:
                    pwm_config.output_pins[1] = led_pins[3 - step + offset];
                    pwm_config.output_pins[2] = led_pins[4 + step - offset];
                    break;
                default:
                    nrf_gpio_pin_set(led_pins[3 - step + offset]);
                    nrf_gpio_pin_set(led_pins[4 + step - offset]);
            }
        }

        if ((slot <= 3 && slot > (3 - step + slide_leds)) ||
                (slot >= 4 && slot < (4 + step - slide_leds))) {
            nrf_gpio_pin_set(led_pins[slot]);
            for (uint8_t j = 0; j < 4; j++) {
                if (pwm_config.output_pins[j] == led_pins[slot]) {
                    pwm_config.output_pins[j] = NRF_DRV_PWM_PIN_NOT_USED;
                }
            }
        }

        nrfx_pwm_uninit(&pwm0_ins);
        nrf_drv_pwm_init(&pwm0_ins, &pwm_config, NULL);
        nrf_drv_pwm_simple_playback(&pwm0_ins, &seq, 1, NRF_DRV_PWM_FLAG_LOOP);
        rgb_marquee_delay_ms(60);
    }
}

void rgb_marquee_symmetric_in(uint32_t color, uint8_t slot) {
    if (settings_get_led_brightness() == 0u) {
        set_slot_light_rgb(color);
        return;
    }

    uint32_t *led_pins = hw_get_led_array();

    //Adjust the color
    set_slot_light_rgb(color);
    pwm_sequ_val.channel_3 = 950;
    pwm_sequ_val.channel_2 = 770;
    pwm_sequ_val.channel_1 = 770;
    pwm_sequ_val.channel_0 = 950;

    const uint8_t half_leds = 4;
    const uint8_t slide_leds = 2;
    const uint8_t solid_leds = 6;
    for (uint8_t step = 0; step < slide_leds + solid_leds + half_leds + slide_leds; step++) {
        //Close all channels
        pwm_config.output_pins[0] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[1] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[2] = NRF_DRV_PWM_PIN_NOT_USED;
        pwm_config.output_pins[3] = NRF_DRV_PWM_PIN_NOT_USED;
        for (uint8_t i = 0; i < RGB_LIST_NUM; i++) {
            nrf_gpio_pin_clear(led_pins[i]);
        }

        const uint8_t length = slide_leds + solid_leds + slide_leds;
        for (uint8_t offset = 0; offset < length; offset++) {
            if (step < offset || step >= (offset + half_leds)) continue;
            switch (offset) {
                case 0:
                case length - 1:
                    pwm_config.output_pins[0] = led_pins[0 + step - offset];
                    pwm_config.output_pins[3] = led_pins[7 - step + offset];
                    break;
                case 1:
                case length - 2:
                    pwm_config.output_pins[1] = led_pins[0 + step - offset];
                    pwm_config.output_pins[2] = led_pins[7 - step + offset];
                    break;
                default:
                    nrf_gpio_pin_set(led_pins[0 + step - offset]);
                    nrf_gpio_pin_set(led_pins[7 - step + offset]);
            }
        }

        if ((slot <= 3 && slot > (0 + step - slide_leds)) ||
                (slot >= 4 && slot < (7 - step + slide_leds))) {
            nrf_gpio_pin_set(led_pins[slot]);
            for (uint8_t j = 0; j < 4; j++) {
                if (pwm_config.output_pins[j] == led_pins[slot]) {
                    pwm_config.output_pins[j] = NRF_DRV_PWM_PIN_NOT_USED;
                }
            }
        }

        nrfx_pwm_uninit(&pwm0_ins);
        nrf_drv_pwm_init(&pwm0_ins, &pwm_config, NULL);
        nrf_drv_pwm_simple_playback(&pwm0_ins, &seq, 1, NRF_DRV_PWM_FLAG_LOOP);
        bsp_delay_ms(60);
    }
}

/**
 * @brief Whether the current lighting effect enables
 *
 * @return true Make the state, flickering in the lighting effect
 * @return false The state is prohibited, in the state of ordinary card slot indicator
 */
bool rgb_marquee_is_enabled(void) {
    if (!g_usb_led_marquee_enable) {
        return false;
    }
    uint8_t animation_config = settings_get_animation_config();
    return animation_config == SettingsAnimationModeFull ||
           animation_config == SettingsAnimationModeSymmetric;
}
