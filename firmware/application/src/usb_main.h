#ifndef USB_MAIN_H
#define USB_MAIN_H

#include <stdint.h>
#include <stdbool.h>

bool usb_cdc_try_event(const void *buffer, uint16_t length);
void usb_cdc_init(void);
void usb_cdc_process(void);
bool usb_cdc_has_pending_rx(void);
void usb_cdc_write(const void *p_buf, uint16_t length);
bool is_usb_working(void);

#endif
