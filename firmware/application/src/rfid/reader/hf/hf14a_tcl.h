#ifndef HF14A_TCL_H
#define HF14A_TCL_H

#include <stdbool.h>
#include <stdint.h>

#define HF14A_TCL_RC522_FIFO_MAX    64u
#define HF14A_TCL_MAX_WTX_COUNT     16u
#define HF14A_TCL_MAX_CHAIN_BLOCKS  128u
#define HF14A_TCL_MAX_RETRIES       3u
#define HF14A_TCL_DEFAULT_TIMEOUT   600u
#define HF14A_TCL_MAX_TIMEOUT       4000u

typedef struct {
    uint8_t  block_num;
    uint16_t max_tx_inf;
    uint16_t fsc;
} hf14a_tcl_state_t;

typedef uint8_t (*hf14a_tcl_transceive_fn)(
    void *ctx,
    const uint8_t *tx, uint8_t tx_len,
    uint8_t *rx, uint16_t rx_max, uint16_t *rx_len,
    uint16_t timeout_ms);

typedef void (*hf14a_tcl_crc_fn)(const uint8_t *data, uint16_t len, uint8_t out_crc[2]);

/**
 * Parse FSC (PICC maximum frame size) from raw ATS bytes (starting with TL).
 * Defaults to 32 bytes (FSCI=2) when ATS has no T0 byte.
 */
uint16_t hf14a_tcl_parse_fsc(const uint8_t *ats, uint8_t ats_len);

/**
 * Initialize T=CL session state from ATS and hardware TX FIFO limit.
 */
void hf14a_tcl_init(hf14a_tcl_state_t *state, const uint8_t *ats, uint8_t ats_len, uint16_t hw_tx_max);

/**
 * Exchange a full APDU over ISO 14443-4 T=CL.
 * Handles PCD->PICC chaining, PICC->PCD chaining, S(WTX), R(NAK) retries,
 * and CRC validation. Never returns STATUS_HF_TAG_OK with truncated data.
 */
uint8_t hf14a_tcl_transceive(
    hf14a_tcl_state_t *state,
    hf14a_tcl_transceive_fn xfer,
    hf14a_tcl_crc_fn crc_fn,
    void *ctx,
    const uint8_t *apdu, uint16_t apdu_len,
    uint8_t *resp, uint16_t resp_max, uint16_t *resp_len);

/**
 * Send S(DESELECT) best-effort to release the card cleanly.
 */
void hf14a_tcl_deselect(
    hf14a_tcl_transceive_fn xfer,
    hf14a_tcl_crc_fn crc_fn,
    void *ctx);

#endif
