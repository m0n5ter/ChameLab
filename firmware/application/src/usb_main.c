#include "device_state.h"
#include "usb_main.h"

#include <string.h>
#include "syssleep.h"
#include "settings.h"
#include "dataframe.h"
#include "ble_main.h"

#include "app_usbd.h"
#include "app_usbd_cdc_acm.h"
#include "app_usbd_core.h"
#include "app_usbd_serial_num.h"
#include "app_usbd_string_desc.h"
#include <hal/nrf_usbd.h>

#define NRF_LOG_MODULE_NAME usb_cdc
#include "nrf_log.h"
#include "nrf_log_ctrl.h"
#include "nrf_log_default_backends.h"
NRF_LOG_MODULE_REGISTER();

// USB DEFINES START
static void cdc_acm_user_ev_handler(app_usbd_class_inst_t const *p_inst, app_usbd_cdc_acm_user_event_t event);

#define CDC_ACM_COMM_INTERFACE 0
#define CDC_ACM_COMM_EPIN NRF_DRV_USBD_EPIN2

#define CDC_ACM_DATA_INTERFACE 1
#define CDC_ACM_DATA_EPIN NRF_DRV_USBD_EPIN1
#define CDC_ACM_DATA_EPOUT NRF_DRV_USBD_EPOUT1

/** @brief CDC_ACM class instance */
APP_USBD_CDC_ACM_GLOBAL_DEF(m_app_cdc_acm,
                            cdc_acm_user_ev_handler,
                            CDC_ACM_COMM_INTERFACE,
                            CDC_ACM_DATA_INTERFACE,
                            CDC_ACM_COMM_EPIN,
                            CDC_ACM_DATA_EPIN,
                            CDC_ACM_DATA_EPOUT,
                            APP_USBD_CDC_COMM_PROTOCOL_AT_V250);

// USB DEFINES END

// USB CODE START
volatile bool g_usb_connected = false;
volatile bool g_usb_port_opened = false;
volatile bool g_usb_led_marquee_enable = true;
static uint8_t cdc_data_buffer[NRF_DRV_USBD_EPSIZE];
static bool m_rx_arm_pending = false;

// Replies wait here until the host collects them. The CDC driver sends straight from the
// caller's buffer and takes one transfer at a time: a reply made while the previous one was
// still going out used to overwrite it and then fail with NRF_ERROR_BUSY, which reset the
// device. A desktop OS reads a serial port continuously, so that rarely happened there; the
// Android USB Host API reads only when the app asks, and requests sent back to back hit it.
// Two full frames fit (4096 data bytes plus framing each).
#define USB_TX_QUEUE_SIZE 8448
static uint8_t m_tx_queue[USB_TX_QUEUE_SIZE];
static size_t m_tx_head;       // where the next reply goes
static size_t m_tx_tail;       // first byte not yet sent
static size_t m_tx_used;       // queued bytes, including the transfer in flight
static size_t m_tx_in_flight;  // bytes of the transfer the driver is sending

static void usb_tx_reset(void) {
    m_tx_head = m_tx_tail = m_tx_used = m_tx_in_flight = 0;
}

/** @brief Hands the driver the next contiguous run of queued bytes, unless a transfer is going out. */
static void usb_tx_kick(void) {
    if (m_tx_in_flight != 0 || m_tx_used == 0) return;
    if (!g_usb_port_opened) {
        usb_tx_reset();
        return;
    }
    if (!app_usbd_active_check()) {
        // USBD is temporarily suspending/resuming; keep queued bytes until SUSTATE_ACTIVE.
        return;
    }
    size_t chunk = MIN(m_tx_used, USB_TX_QUEUE_SIZE - m_tx_tail);
    ret_code_t ret = app_usbd_cdc_acm_write(&m_app_cdc_acm, &m_tx_queue[m_tx_tail], chunk);
    if (ret == NRF_SUCCESS) {
        m_tx_in_flight = chunk;
    } else if (ret == NRF_ERROR_INVALID_STATE && g_usb_port_opened && !app_usbd_active_check()) {
        // USBD left SUSTATE_ACTIVE; usb_cdc_process() retries once active again.
        return;
    } else if (ret != NRF_ERROR_BUSY) {
        // The port went away (closed, unplugged): nobody is left to read the replies.
        NRF_LOG_WARNING("USB reply dropped, write failed: %d", ret);
        usb_tx_reset();
    }
    // NRF_ERROR_BUSY: a transfer we no longer track is finishing; its TX_DONE sends ours.
}

static void usb_cdc_arm_rx(void) {
    if (!g_usb_port_opened) {
        m_rx_arm_pending = false;
        return;
    }
    if (!app_usbd_active_check()) {
        // Do not call app_usbd_cdc_acm_read_any() while USBD is not active: the SDK sets
        // rx_transfer[0].p_buf before app_usbd_ep_handled_transfer() fails with
        // NRF_ERROR_INVALID_STATE and does not clear it back to NULL.
        m_rx_arm_pending = true;
        return;
    }

    m_rx_arm_pending = false;
    while (g_usb_port_opened && app_usbd_active_check()) {
        ret_code_t ret = app_usbd_cdc_acm_read_any(&m_app_cdc_acm, cdc_data_buffer, sizeof(cdc_data_buffer));
        if (ret == NRF_SUCCESS) {
            size_t size = app_usbd_cdc_acm_rx_size(&m_app_cdc_acm);
            data_frame_receive(cdc_data_buffer, size);
            if (app_usbd_cdc_acm_bytes_stored(&m_app_cdc_acm) > 0) {
                // Let the main loop process a completed frame before draining further buffered bytes.
                m_rx_arm_pending = true;
                return;
            }
            continue;
        }
        if (ret == NRF_ERROR_IO_PENDING || ret == NRF_ERROR_BUSY) {
            return;
        }
        NRF_LOG_WARNING("CDC ACM read_any failed: %d", ret);
        m_rx_arm_pending = g_usb_port_opened;
        return;
    }
    if (g_usb_port_opened) {
        m_rx_arm_pending = true;
    }
}

static void usb_port_set_open(bool open) {
    device_state_disconnect();
    g_usb_port_opened = open;
    ble_usb_cdc_set_open(open);
}

/** @brief User event handler @ref app_usbd_cdc_acm_user_ev_handler_t */
static void cdc_acm_user_ev_handler(app_usbd_class_inst_t const *p_inst, app_usbd_cdc_acm_user_event_t event) {

    // app_usbd_cdc_acm_t const *p_cdc_acm = app_usbd_cdc_acm_class_get(p_inst);

    switch (event) {
        case APP_USBD_CDC_ACM_USER_EVT_PORT_OPEN: {
            NRF_LOG_INFO("CDC ACM port opened");
            usb_tx_reset();
            data_frame_reset();
            usb_port_set_open(true);
            usb_cdc_arm_rx();
            break;
        }

        case APP_USBD_CDC_ACM_USER_EVT_PORT_CLOSE:
            NRF_LOG_INFO("CDC ACM port closed");
            m_rx_arm_pending = false;
            usb_port_set_open(false);
            usb_tx_reset();
            data_frame_reset();
            g_usb_led_marquee_enable = true;
            break;

        case APP_USBD_CDC_ACM_USER_EVT_TX_DONE:
            if (m_tx_in_flight != 0) {
                m_tx_tail = (m_tx_tail + m_tx_in_flight) % USB_TX_QUEUE_SIZE;
                m_tx_used -= m_tx_in_flight;
                m_tx_in_flight = 0;
            }
            usb_tx_kick();
            break;

        case APP_USBD_CDC_ACM_USER_EVT_RX_DONE: {
            // Get amount of data transfered to process data
            size_t size = app_usbd_cdc_acm_rx_size(&m_app_cdc_acm);
            data_frame_receive(cdc_data_buffer, size);

            // Setup next transfer
            usb_cdc_arm_rx();
            break;
        }
        default:
            break;
    }
}

static void usbd_user_ev_handler(app_usbd_event_type_t event) {
    switch (event) {
        case APP_USBD_EVT_DRV_SUSPEND:
            NRF_LOG_INFO("USB SUSPEND");
            // Stay out of app_usbd_suspend_req() (nrfx_usbd_suspend aborts endpoints without
            // clearing app_usbd_cdc_acm transfer state). Unmask SOF while suspended so host
            // bus activity without a RESUME signal (nRF52840 Errata 211) wakes app_usbd.
            nrf_usbd_event_clear(NRF_USBD_EVENT_SOF);
            nrf_usbd_int_enable(NRF_USBD_INT_SOF_MASK);
            break;

        case APP_USBD_EVT_DRV_RESUME:
            NRF_LOG_INFO("USB RESUME");
            nrf_usbd_int_disable(NRF_USBD_INT_SOF_MASK);
            nrf_usbd_event_clear(NRF_USBD_EVENT_SOF);
            nrf_drv_usbd_force_bus_wakeup();
            break;

        case APP_USBD_EVT_DRV_RESET:
            NRF_LOG_INFO("USB RESET");
            nrf_usbd_int_disable(NRF_USBD_INT_SOF_MASK);
            nrf_usbd_event_clear(NRF_USBD_EVENT_SOF);
            m_rx_arm_pending = false;
            usb_port_set_open(false);
            usb_tx_reset();
            data_frame_reset();
            break;

        case APP_USBD_EVT_STARTED:
            NRF_LOG_INFO("USB STARTED");
            break;

        case APP_USBD_EVT_STOPPED:
            NRF_LOG_INFO("USB STOPPED");
            if (nrf_drv_usbd_is_enabled()) {
                nrf_usbd_int_disable(NRF_USBD_INT_SOF_MASK);
                nrf_usbd_event_clear(NRF_USBD_EVENT_SOF);
            }
            m_rx_arm_pending = false;
            usb_port_set_open(false);
            usb_tx_reset();
            data_frame_reset();
            app_usbd_disable();
            break;

        case APP_USBD_EVT_POWER_DETECTED:
            sleep_timer_stop();
            NRF_LOG_INFO("USB power detected");
            if (!nrf_drv_usbd_is_enabled()) {
                app_usbd_enable();
            }
            // Match VBUS wake-up: keep BLE discoverable until a host actually opens USB CDC.
            advertising_start(false);
            g_usb_led_marquee_enable = true;
            break;

        case APP_USBD_EVT_POWER_REMOVED:
            sleep_timer_start(settings_get_sleep_timeout());
            NRF_LOG_INFO("USB power removed");
            if (nrf_drv_usbd_is_enabled()) {
                nrf_usbd_int_disable(NRF_USBD_INT_SOF_MASK);
                nrf_usbd_event_clear(NRF_USBD_EVENT_SOF);
            }
            m_rx_arm_pending = false;
            g_usb_connected = false;
            usb_port_set_open(false);
            usb_tx_reset();
            data_frame_reset();
            g_usb_led_marquee_enable = false;
            app_usbd_stop();
            break;

        case APP_USBD_EVT_POWER_READY:
            NRF_LOG_INFO("USB ready");
            g_usb_connected = true;
            app_usbd_start();
            break;

        default:
            // NRF_LOG_INFO("Other usb event: %d", event);
            break;
    }
}

// USB CODE END

void usb_cdc_init(void) {
    ret_code_t ret;
    static const app_usbd_config_t usbd_config = {
        .ev_state_proc = usbd_user_ev_handler
    };

    app_usbd_serial_num_generate();

    ret = app_usbd_init(&usbd_config);
    APP_ERROR_CHECK(ret);

    app_usbd_class_inst_t const *class_cdc_acm = app_usbd_cdc_acm_class_inst_get(&m_app_cdc_acm);
    ret = app_usbd_class_append(class_cdc_acm);
    APP_ERROR_CHECK(ret);
}

/**
 * @brief Queues a reply for the host; it goes out once the replies before it have been read.
 * Main loop context only, like the USB event processing that sends the queue on.
 */
void usb_cdc_write(const void *p_buf, uint16_t length) {
    if (length > USB_TX_QUEUE_SIZE - m_tx_used) {
        // The host has stopped reading: losing this reply beats resetting the device.
        NRF_LOG_WARNING("USB reply dropped, %d bytes still unread", m_tx_used);
        return;
    }
    const uint8_t *src = p_buf;
    size_t first = MIN((size_t)length, USB_TX_QUEUE_SIZE - m_tx_head);
    memcpy(&m_tx_queue[m_tx_head], src, first);
    memcpy(m_tx_queue, src + first, length - first);
    m_tx_head = (m_tx_head + length) % USB_TX_QUEUE_SIZE;
    m_tx_used += length;
    usb_tx_kick();
}

// Reserve room for a maximum command reply; events must never crowd it out.
bool usb_cdc_try_event(const void *buffer, uint16_t length) {
    if (!is_usb_working() || USB_TX_QUEUE_SIZE - m_tx_used < (size_t)length + 4106) return false;
    usb_cdc_write(buffer, length);
    return true;
}

// override fputc to printf to cdc serial
/* dont't enable
int fputc(int ch, FILE *f){
    static int ch_static;
    ch_static = ch;

    // must cdc is available
    if (g_usb_port_opened && g_usb_connected) {
        // send and wait done.
        ret_code_t ret;
        do {
            ret = app_usbd_cdc_acm_write(&m_app_cdc_acm, &ch_static, 1);
        } while(ret == NRF_ERROR_BUSY);

        // error log
        if (ret != NRF_SUCCESS) {
            NRF_LOG_ERROR("CDC ACM Unavailable, fputc: %c, return code: %d", ch_static, ret);
        }
    }

    return ch;
}
*/

void usb_cdc_process(void) {
    if (!g_usb_port_opened || !app_usbd_active_check()) {
        return;
    }
    if (m_rx_arm_pending) {
        usb_cdc_arm_rx();
    }
    usb_tx_kick();
}

bool usb_cdc_has_pending_rx(void) {
    return m_rx_arm_pending && g_usb_port_opened && app_usbd_active_check();
}

bool is_usb_working(void) {
    return g_usb_port_opened;
}
