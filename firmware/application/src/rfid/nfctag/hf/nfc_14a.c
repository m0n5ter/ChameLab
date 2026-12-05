#include <hal/nrf_nfct.h>
#include <nrfx_nfct.h>
#include <nrf_gpio.h>
#include <nrf_soc.h>
#include <nrf_delay.h>
#include <nrfx_timer.h>
#include <nrfx_ppi.h>

#define NRF_LOG_MODULE_NAME nfc
#include "nrf_log.h"
#include "nrf_log_ctrl.h"
#include "nrf_log_default_backends.h"
NRF_LOG_MODULE_REGISTER();

#include "hex_utils.h"
#include "crc_utils.h"
#include "parity.h"
#include "nfc_mf1.h"
#include "byte_mirror.h"

#include "rfid_main.h"
#include "syssleep.h"
#include "settings.h"
#include "tag_emulation.h"


#if NFC_TAG_14A_RX_PARITY_AUTO_DEL_ENABLE
#define NRF_NFCT_PARITY_FRAMECONFIG 0x05;
#else
#define NRF_NFCT_PARITY_FRAMECONFIG 0x04;
#endif

//Use macro definition data to receive data enable to achieve
#define NRFX_NFCT_RX_BYTES                                                                                          \
    do {                                                                                                            \
        NRF_NFCT->RXD.FRAMECONFIG = NRF_NFCT_PARITY_FRAMECONFIG;                                                    \
        NRF_NFCT->PACKETPTR = (uint32_t)m_nfc_rx_buffer;                                                            \
        NRF_NFCT->MAXLEN = ((uint32_t)MAX_NFC_RX_BUFFER_SIZE << NFCT_MAXLEN_MAXLEN_Pos) & NFCT_MAXLEN_MAXLEN_Msk;   \
        NRF_NFCT->INTENSET = (NRF_NFCT_INT_RXFRAMESTART_MASK |                                                      \
                              NRF_NFCT_INT_RXFRAMEEND_MASK |                                                        \
                              NRF_NFCT_INT_RXERROR_MASK);                                                           \
        NRF_NFCT->TASKS_ENABLERXDATA = 1;                                                                           \
    } while(0);


//14443A protocol status machine
nfc_tag_14a_state_t m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;

// 14443A protocol processor
nfc_tag_14a_handler_t m_tag_handler = {
    .cb_reset = NULL,       // Tag Reset callback
    .cb_state = NULL,       // Label status machine callback
    .get_coll_res = NULL,   // Obtain packaging of anti -conflict resources of labels
};

// RATS FSDI length check table
const uint16_t ats_fsdi_table[] = {
    // 0 - 8
    16, 24, 32, 40, 48, 64, 96, 128, 256,
    // 9 - F
    256, 256, 256, 256, 256, 256, 256,
};

// Whether it is responding to
static volatile bool m_is_responded = false;
// Track HFXO request balanced across FIELD_DETECTED / FIELD_LOST / sense_switch(false)
static volatile bool m_hf_hfclk_requested = false;

static inline void nfc_14a_hfclk_request(void) {
    if (!m_hf_hfclk_requested) {
        m_hf_hfclk_requested = true;
        sd_clock_hfclk_request();
    }
}

static inline void nfc_14a_hfclk_release(void) {
    if (m_hf_hfclk_requested) {
        m_hf_hfclk_requested = false;
        sd_clock_hfclk_release();
    }
}
// Receiving buffer
static uint8_t m_nfc_rx_buffer[MAX_NFC_RX_BUFFER_SIZE] = { 0x00 };

/* Optional sniff callback - fires for every received frame */
static nfc_tag_14a_sniff_cb_t m_sniff_cb = NULL;

void nfc_tag_14a_set_sniff_cb(nfc_tag_14a_sniff_cb_t cb) {
    m_sniff_cb = cb;
}

void nfc_tag_14a_clear_sniff_cb(void) {
    m_sniff_cb = NULL;
}

/* TX sniff: captures card→reader frames at TX_FRAMESTART */
static nfc_tag_14a_tx_sniff_cb_t m_tx_sniff_cb = NULL;

/* TIMER3 belongs to timed sniffing; TIMER1 is reserved for MF1 RX streaming.
 * TIMER4 belongs to the NFCT driver's field workarounds.
 * PPI captures the actual NFCT events, independent
 * of interrupt latency or the time spent answering a reader. At 16 MHz the
 * 32-bit counter covers the full 30-second capture without wrapping. */
static const nrfx_timer_t m_sniff_timer = NRFX_TIMER_INSTANCE(3);
static nrf_ppi_channel_t m_sniff_ppi[4];
static uint8_t m_sniff_ppi_count;
static bool m_sniff_timer_initialized;
static nfc_tag_14a_timed_sniff_cb_t m_timed_sniff_cb;

static void sniff_timer_handler(nrf_timer_event_t event, void *context) {
    /* Capture only: no compare interrupts are enabled. */
    (void)event;
    (void)context;
}

void nfc_tag_14a_stop_timed_sniff(void) {
    m_timed_sniff_cb = NULL;
    while (m_sniff_ppi_count > 0) {
        nrfx_ppi_channel_free(m_sniff_ppi[--m_sniff_ppi_count]);
    }
    if (m_sniff_timer_initialized) {
        nrfx_timer_uninit(&m_sniff_timer);
        m_sniff_timer_initialized = false;
    }
}

bool nfc_tag_14a_start_timed_sniff(nfc_tag_14a_timed_sniff_cb_t cb) {
    if (m_sniff_timer_initialized) return false;
    nrfx_timer_config_t config = NRFX_TIMER_DEFAULT_CONFIG;
    config.frequency = NRF_TIMER_FREQ_16MHz;
    config.bit_width = NRF_TIMER_BIT_WIDTH_32;
    if (nrfx_timer_init(&m_sniff_timer, &config, sniff_timer_handler) != NRFX_SUCCESS) return false;
    m_sniff_timer_initialized = true;
    const nrf_nfct_event_t events[] = {
        NRF_NFCT_EVENT_RXFRAMESTART, NRF_NFCT_EVENT_RXFRAMEEND,
        NRF_NFCT_EVENT_TXFRAMESTART, NRF_NFCT_EVENT_TXFRAMEEND
    };
    for (uint8_t i = 0; i < 4; i++) {
        nrf_timer_cc_write(m_sniff_timer.p_reg, (nrf_timer_cc_channel_t)i, UINT32_MAX);
        if (nrfx_ppi_channel_alloc(&m_sniff_ppi[i]) != NRFX_SUCCESS) {
            nfc_tag_14a_stop_timed_sniff();
            return false;
        }
        m_sniff_ppi_count++;
        if (nrfx_ppi_channel_assign(m_sniff_ppi[i], nrf_nfct_event_address_get(events[i]),
                nrfx_timer_task_address_get(&m_sniff_timer,
                    (nrf_timer_task_t)(NRF_TIMER_TASK_CAPTURE0 + i * sizeof(uint32_t)))) != NRFX_SUCCESS) {
            nfc_tag_14a_stop_timed_sniff();
            return false;
        }
    }
    nrfx_timer_clear(&m_sniff_timer);
    nrfx_timer_enable(&m_sniff_timer);
    for (uint8_t i = 0; i < 4; i++) {
        if (nrfx_ppi_channel_enable(m_sniff_ppi[i]) != NRFX_SUCCESS) {
            nfc_tag_14a_stop_timed_sniff();
            return false;
        }
    }
    m_timed_sniff_cb = cb;
    return true;
}

static void timed_sniff_frame(const uint8_t *data, uint16_t bits, bool is_tx) {
    if (m_timed_sniff_cb == NULL) return;
    uint8_t first = is_tx ? 2 : 0;
    uint32_t start = nrf_timer_cc_read(m_sniff_timer.p_reg, (nrf_timer_cc_channel_t)first);
    uint32_t end = nrf_timer_cc_read(m_sniff_timer.p_reg, (nrf_timer_cc_channel_t)(first + 1));
    /* Ignore a partial frame already in flight when capture was enabled. */
    if (start == UINT32_MAX || end == UINT32_MAX || end < start) return;
    m_timed_sniff_cb(data, bits, is_tx, start, end - start);
}

void nfc_tag_14a_set_tx_sniff_cb(nfc_tag_14a_tx_sniff_cb_t cb) {
    m_tx_sniff_cb = cb;
}

void nfc_tag_14a_clear_tx_sniff_cb(void) {
    m_tx_sniff_cb = NULL;
}

// RX streaming decrypt callback
static nfc_tag_14a_rx_stream_cb_t m_rx_stream_cb = NULL;
// Disabled mid-frame TIMER1 polling: EasyDMA may not have committed partial bytes yet;
// invoke m_rx_stream_cb only at RX_FRAMEEND when the DMA buffer is complete.
#define NFC_14A_RX_STREAM_TIMER_ENABLE 0
#if NFC_14A_RX_STREAM_TIMER_ENABLE
/* TIMER1, PPI-armed off NFCT_EVENTS_RXFRAMESTART.
 * TIMER3 remains available to hardware-timed sniffing.
 * Stopped/reset in NRFX_NFCT_EVT_RX_FRAMEEND */
#define NFC_RX_STREAM_TICK_US    95u  // 10 bits x 9.44us/bit
static const nrfx_timer_t m_rx_stream_timer = NRFX_TIMER_INSTANCE(1);
static nrf_ppi_channel_t m_rx_stream_ppi_channel;      // RXFRAMESTART -> CLEAR+START
static nrf_ppi_channel_t m_rx_stream_ppi_stop_channel; // RXFRAMEEND   -> SHUTDOWN
static bool              m_rx_stream_timer_initted = false;
static bool              m_rx_stream_ppi_initted = false;
static volatile uint16_t m_rx_stream_ticks = 0;

static void nfc_tag_14a_rx_stream_timer_handler(nrf_timer_event_t event_type, void *p_ctx) {
    (void)p_ctx;
    if (event_type != NRF_TIMER_EVENT_COMPARE0) {
        return;
    }
    m_rx_stream_ticks++;
    if (m_rx_stream_cb != NULL) {
        uint32_t ready_bits = (uint32_t)m_rx_stream_ticks * 8;
        if (ready_bits > MAX_NFC_RX_BUFFER_SIZE * 8) ready_bits = MAX_NFC_RX_BUFFER_SIZE * 8;
        m_rx_stream_cb(m_nfc_rx_buffer, ready_bits, false);
    }
}

/* Lazily init the TIMER + PPI channel. Called only when a consumer
 * registers the streaming cb, so non-MF1 tag types never pay for this. */
static void nfc_tag_14a_rx_stream_arm(void) {
    if (!m_rx_stream_timer_initted) {
        nrfx_timer_config_t cfg = NRFX_TIMER_DEFAULT_CONFIG;
        cfg.frequency = NRF_TIMER_FREQ_1MHz;
        cfg.mode = NRF_TIMER_MODE_TIMER;
        cfg.bit_width = NRF_TIMER_BIT_WIDTH_16;
        // Match NFCT_IRQn priority so RX_FRAMEEND cannot preempt an active TIMER1
        // streaming tick and race on m_rx_pre_* / Crypto1 state.
        cfg.interrupt_priority = NRFX_NFCT_CONFIG_IRQ_PRIORITY;
        if (nrfx_timer_init(&m_rx_stream_timer, &cfg, nfc_tag_14a_rx_stream_timer_handler) == NRFX_SUCCESS) {
            nrfx_timer_extended_compare(&m_rx_stream_timer, NRF_TIMER_CC_CHANNEL0,
                                         nrfx_timer_us_to_ticks(&m_rx_stream_timer, NFC_RX_STREAM_TICK_US),
                                         NRF_TIMER_SHORT_COMPARE0_CLEAR_MASK, true);
            m_rx_stream_timer_initted = true;
        }
    }
    if (m_rx_stream_timer_initted && !m_rx_stream_ppi_initted) {
        if (nrfx_ppi_channel_alloc(&m_rx_stream_ppi_channel) != NRFX_SUCCESS) return;
        if (nrfx_ppi_channel_alloc(&m_rx_stream_ppi_stop_channel) != NRFX_SUCCESS) {
            nrfx_ppi_channel_free(m_rx_stream_ppi_channel);
            return;
        }
        if (nrfx_ppi_channel_assign(m_rx_stream_ppi_channel,
                                     nrf_nfct_event_address_get(NRF_NFCT_EVENT_RXFRAMESTART),
                                     nrfx_timer_task_address_get(&m_rx_stream_timer, NRF_TIMER_TASK_CLEAR)) != NRFX_SUCCESS ||
            nrfx_ppi_channel_fork_assign(m_rx_stream_ppi_channel,
                                          nrfx_timer_task_address_get(&m_rx_stream_timer, NRF_TIMER_TASK_START)) != NRFX_SUCCESS ||
            nrfx_ppi_channel_assign(m_rx_stream_ppi_stop_channel,
                                     nrf_nfct_event_address_get(NRF_NFCT_EVENT_RXFRAMEEND),
                                     nrfx_timer_task_address_get(&m_rx_stream_timer, NRF_TIMER_TASK_SHUTDOWN)) != NRFX_SUCCESS) {
            nrfx_ppi_channel_free(m_rx_stream_ppi_channel);
            nrfx_ppi_channel_free(m_rx_stream_ppi_stop_channel);
            return;
        }
        m_rx_stream_ppi_initted = true;
    }
    if (m_rx_stream_ppi_initted) {
        nrfx_ppi_channel_enable(m_rx_stream_ppi_channel);
        nrfx_ppi_channel_enable(m_rx_stream_ppi_stop_channel);
    }
}

static void nfc_tag_14a_rx_stream_stop_timer(void) {
    if (m_rx_stream_timer_initted) {
        nrfx_timer_disable(&m_rx_stream_timer);
        nrf_timer_event_clear(m_rx_stream_timer.p_reg, NRF_TIMER_EVENT_COMPARE0);
        NVIC_ClearPendingIRQ(TIMER1_IRQn);
    }
    m_rx_stream_ticks = 0;
}

static void nfc_tag_14a_rx_stream_disarm(void) {
    if (m_rx_stream_ppi_initted) {
        nrfx_ppi_channel_disable(m_rx_stream_ppi_channel);
        nrfx_ppi_channel_disable(m_rx_stream_ppi_stop_channel);
    }
    nfc_tag_14a_rx_stream_stop_timer();
}
#endif

void nfc_tag_14a_set_rx_stream_cb(nfc_tag_14a_rx_stream_cb_t cb) {
    m_rx_stream_cb = cb;
#if NFC_14A_RX_STREAM_TIMER_ENABLE
    if (cb != NULL) nfc_tag_14a_rx_stream_arm();
    else nfc_tag_14a_rx_stream_disarm();
#endif
}

void nfc_tag_14a_clear_rx_stream_cb(void) {
    m_rx_stream_cb = NULL;
#if NFC_14A_RX_STREAM_TIMER_ENABLE
    nfc_tag_14a_rx_stream_disarm();
#endif
}

static void nfc_tag_14a_rx_stream_release(void) {
    nfc_tag_14a_clear_rx_stream_cb();
#if NFC_14A_RX_STREAM_TIMER_ENABLE
    if (m_rx_stream_ppi_initted) {
        nrfx_ppi_channel_free(m_rx_stream_ppi_channel);
        nrfx_ppi_channel_free(m_rx_stream_ppi_stop_channel);
        m_rx_stream_ppi_initted = false;
    }
    if (m_rx_stream_timer_initted) {
        nrfx_timer_uninit(&m_rx_stream_timer);
        m_rx_stream_timer_initted = false;
    }
#endif
}

/* Passive sniff mode: suppress all tag TX responses so the CU does not
 * participate in anticollision and avoids colliding with the real card. */
static bool m_sniff_passive = false;

void nfc_tag_14a_set_sniff_passive(bool passive) {
    m_sniff_passive = passive;
}
static uint8_t m_nfc_tx_buffer[MAX_NFC_TX_BUFFER_SIZE] = { 0x00 };
// The N -secondary connection needs to use SAK, when the "third 'bit' in SAK is 1 is 1, the logo UID is incomplete
static uint8_t m_uid_incomplete_sak[] = { 0x04, 0xda, 0x17 };
// Reset nfc peripheral after field lost?
static bool reset_if_field_lost = false; // default is 'false', Unless there is a genuine need for a reset.


/**
 * @brief Calculate BCC
 *
 */
void nfc_tag_14a_create_bcc(uint8_t *pbtData, size_t szLen, uint8_t *pbtBcc) {
    // It is best to reset it when using the output buffer
    *pbtBcc = 0x00;
    do {
        *pbtBcc ^= *pbtData++;
    } while (--szLen);
}

/**
 * @brief Add BCC to the end of the data streaming
 *
 */
inline void nfc_tag_14a_append_bcc(uint8_t *pbtData, size_t szLen) {
    nfc_tag_14a_create_bcc(pbtData, szLen, pbtData + szLen);
}

/**
 * @brief Add CRC at the end of the data flow, remember:
 *  PBTData must have enough length to accommodate the CRC calculation results (two bytes)
 *
 */
inline void nfc_tag_14a_append_crc(uint8_t *pbtData, size_t szLen) {
    calc_14a_crc_lut(pbtData, szLen, &pbtData[szLen]);
}

/**
 * @brief Check whether the CRC is correct
 *
 */
bool nfc_tag_14a_checks_crc(uint8_t *pbtData, size_t szLen) {
    //if (szLen < 3) return false;
    uint8_t crc_calc[2];
    calc_14a_crc_lut(pbtData, szLen - 2, crc_calc);
    // NRF_LOG_INFO("%02x%02x ,  %02x%02x", pbtData[szLen - 2], pbtData[szLen - 1], crc_calc[0], crc_calc[1]);
    return pbtData[szLen - 2] == crc_calc[0] && pbtData[szLen - 1] == crc_calc[1];
}

/**
* @brief  : Bit frames for packaging ISO14443A
* Automatically conduct the merger of the parity of the coupling school and the data of the data
* @param   pbtTx: bitstream to be transmitted
*          szTxBits: The length of the buffer
*          pbtTxPar: bitstream of the puppet school inspection, the length of this data must be szTxBits / 8, that is,
* In fact, the composition of the bitstream after the merger is:
*                    data(1byte) - par(1bit) - data(1byte) - par(1bit) ...
*                      00001000  -   0       - 10101110    - 1
*                    This similar data structure
*          pbtFrame: The final assembled data buffer
* @retval :The length of the bitstream assembly results buffer. Note that it is the length of the bit.
*/
uint8_t nfc_tag_14a_wrap_frame(const uint8_t *pbtTx, const size_t szTxBits, const uint8_t *pbtTxPar, uint8_t *pbtFrame) {
    uint8_t btData;
    uint32_t uiBitPos;
    uint32_t uiDataPos = 0;
    size_t szBitsLeft = szTxBits;
    size_t szFrameBits = 0;

    // Make sure we should frame at least something
    if (szBitsLeft == 0)
        return 0;

    // Handle a short response (1byte) as a special case
    if (szBitsLeft < 9) {
        *pbtFrame = *pbtTx;
        szFrameBits = szTxBits;
        return szFrameBits;
    }
    // We start by calculating the frame length in bits
    szFrameBits = szTxBits + (szTxBits / 8);

    // Parse the data bytes and add the parity bits
    // This is really a sensitive process, mirror the frame bytes and append parity bits
    // buffer = mirror(frame-byte) + parity + mirror(frame-byte) + parity + ...
    // split "buffer" up in segments of 8 bits again and mirror them
    // air-bytes = mirror(buffer-byte) + mirror(buffer-byte) + mirror(buffer-byte) + ..
    while (1) {
        // Reset the temporary frame byte;
        uint8_t btFrame = 0;

        for (uiBitPos = 0; uiBitPos < 8; uiBitPos++) {
            // Copy as much data that fits in the frame byte
            btData = byte_mirror[pbtTx[uiDataPos]];
            btFrame |= (btData >> uiBitPos);
            // Save this frame byte
            *pbtFrame = byte_mirror[btFrame];
            // Set the remaining bits of the date in the new frame byte and append the parity bit
            btFrame = (btData << (8 - uiBitPos));
            btFrame |= ((pbtTxPar[uiDataPos] & 0x01) << (7 - uiBitPos));
            // Backup the frame bits we have so far
            pbtFrame++;
            *pbtFrame = byte_mirror[btFrame];
            // Increase the data (without parity bit) position
            uiDataPos++;
            // Test if we are done
            if (szBitsLeft < 9)
                return szFrameBits;
            szBitsLeft -= 8;
        }
        // Every 8 data bytes we lose one frame byte to the parities
        pbtFrame++;
    }
}

/**
* @brief  :Bit frame of ISO14443A
*           Automatically perform the unpacking of the puppet school inspection and the data
* @param  :pbtFrame: bitstream that will be dismissed
*          szFrameBits:The length of the buffer
*          pbtRx:Caps, data areas, data areas, data areas, data areas, data areas.
*          pbtRxPar: The buffer of the bitstream Store after the packaging, the coupling school inspection area
* @retval :The data length of the bitstream packaging, note that the length of the data area is the length of the data area.retval / 8
*/
/* Return type MUST be 16-bit: this returns the de-parity'd data-bit count,
 * which exceeds 255 for any received frame of >=32 bytes. A uint8_t return
 * wraps it mod 256, silently truncating every large reader->tag command
 * (e.g. an ISO14443-4 APDU of 32+ bytes: a 44-byte frame -> 352 data bits
 * -> 352 & 0xFF = 96 bits = 12 bytes reached the caller). */
uint16_t nfc_tag_14a_unwrap_frame(const uint8_t *pbtFrame, const size_t szFrameBits, uint8_t *pbtRx, uint8_t *pbtRxPar) {
    // Make sure we should frame at least something
    if (szFrameBits == 0)
        return 0;

    // Handle a short response (1byte) as a special case
    if (szFrameBits < 9) {
        *pbtRx = *pbtFrame;
        return (uint16_t)szFrameBits;
    }

    // Calculate the data length in bits
    size_t szRxBits = szFrameBits - (szFrameBits / 9);
    uint32_t byteCount = (uint32_t)((szRxBits + 7) / 8);

    // Parse the frame bytes, remove the parity bits and store them in the parity array
    // This process is the reverse of WrapFrame(), look there for more info
    const uint8_t *pbtFramePos = pbtFrame;
    for (uint32_t uiDataPos = 0; uiDataPos < byteCount; uiDataPos++) {
        uint8_t uiBitPos = (uint8_t)(uiDataPos & 7);
        uint8_t btFrame = byte_mirror[pbtFramePos[uiDataPos]];
        uint8_t btData = (btFrame << uiBitPos);
        size_t nextFrameByte = uiDataPos + uiDataPos / 8 + 1;
        btFrame = nextFrameByte * 8 < szFrameBits
            ? byte_mirror[pbtFramePos[uiDataPos + 1]] : 0;
        btData |= (btFrame >> (8 - uiBitPos));
        pbtRx[uiDataPos] = byte_mirror[btData];
        if (pbtRxPar != NULL)
            pbtRxPar[uiDataPos] = (btFrame >> (7 - uiBitPos)) & 0x01;
        // Every 8 data bytes we lose one frame byte to the parities
        if (uiBitPos == 7)
            pbtFramePos++;
    }
    return (uint16_t)szRxBits;
}

/**
 * @brief: Function for response reader core implemented
 * @param[in]   data       Send data buffer
 * @param[in]   bytes      Send data length
 * @param[in]   appendCrc  Auto append crc
 * @param[in]   delayMode  Timeslot, delay mode.
 */
static uint16_t m_tx_delay_us = 0;

static inline void nfc_14a_apply_tx_delay(void) {
    if (m_tx_delay_us > 0) {
        nrf_nfct_frame_delay_max_set(NFC_14A_FDT_MAX_EXTENDED);
        nrf_delay_us(m_tx_delay_us);
        m_tx_delay_us = 0;
    }
}

#define NFC_14A_TX_BYTE_CORE(data, bytes, appendCrc, delayMode)                                                  \
    do {                                                                                                         \
        m_is_responded = true;                                                                                   \
        memcpy(m_nfc_tx_buffer, data, bytes);                                                                    \
        NRF_NFCT->PACKETPTR = (uint32_t)(m_nfc_tx_buffer);                                                       \
        NRF_NFCT->TXD.AMOUNT = (bytes << NFCT_TXD_AMOUNT_TXDATABYTES_Pos) & NFCT_TXD_AMOUNT_TXDATABYTES_Msk;     \
        NRF_NFCT->FRAMEDELAYMODE = delayMode;                                                                    \
        uint32_t reg = 0;                                                                                        \
        reg |= NFCT_TXD_FRAMECONFIG_PARITY_Msk;                                                                  \
        reg |= NFCT_TXD_FRAMECONFIG_DISCARDMODE_Msk;                                                             \
        reg |= NFCT_TXD_FRAMECONFIG_SOF_Msk;                                                                     \
        if (appendCrc) {                                                                                         \
            reg |= NFCT_TXD_FRAMECONFIG_CRCMODETX_Msk;                                                           \
        }                                                                                                        \
        NRF_NFCT->TXD.FRAMECONFIG = reg;                                                                         \
        NRF_NFCT->INTENSET = (NRF_NFCT_INT_TXFRAMESTART_MASK | NRF_NFCT_INT_TXFRAMEEND_MASK);                    \
        nfc_14a_apply_tx_delay();                                                                                \
        NRF_NFCT->TASKS_STARTTX = 1;                                                                             \
    } while(0);                                                                                                  \


/**@brief The function of sending the byte flow, this implementation automatically sends SOF
 *
 * @param[in]   data       The byte flow data to be sent
 * @param[in]   bytes       The length of the byte flow to be sent
 * @param[in]   appendCrc  Whether to send the byte flow, automatically send the CRC16 verification automatically
 */
void nfc_tag_14a_tx_bytes(uint8_t *data, uint32_t bytes, bool appendCrc) {
    ASSERT(bytes <= MAX_NFC_TX_BUFFER_SIZE);
    NFC_14A_TX_BYTE_CORE(data, bytes, appendCrc, NRF_NFCT_FRAME_DELAY_MODE_WINDOWGRID);
}

/**
 * @brief: Function for response reader core implemented
 * @param[in]   bits   Send bits length
 * @param[in]   mode   communication mode
 *
 */
#define NFC_14A_TX_BITS_CORE(bits, mode)                                                        \
    do {                                                                                        \
        nrf_nfct_frame_delay_max_set(65535);                                                    \
        NRF_NFCT->PACKETPTR = (uint32_t)(m_nfc_tx_buffer);                                      \
        NRF_NFCT->TXD.AMOUNT = bits;                                                            \
        NRF_NFCT->INTENSET = (NRF_NFCT_INT_TXFRAMESTART_MASK | NRF_NFCT_INT_TXFRAMEEND_MASK);   \
        NRF_NFCT->FRAMEDELAYMODE = mode;                                                        \
        NRF_NFCT->TXD.FRAMECONFIG = NFCT_TXD_FRAMECONFIG_SOF_Msk;                               \
        nfc_14a_apply_tx_delay();                                                               \
        NRF_NFCT->TASKS_STARTTX = 1;                                                            \
    } while(0);                                                                                 \

// No-memcpy TX: caller has already populated m_nfc_tx_buffer.
// Used by the streaming encryption path, continue writes after TASKS_STARTTX
void nfc_tag_14a_tx_bits_direct(uint32_t bits) {
    m_is_responded = true;
    NFC_14A_TX_BITS_CORE(bits, NRF_NFCT_FRAME_DELAY_MODE_WINDOWGRID);
}

// Expose the peripheral tx buffer for in-place frame composition.
uint8_t *nfc_tag_14a_tx_buffer() {
    return m_nfc_tx_buffer;
}

/**@brief The function of sending the BIT stream, this implementation automatically sends SOF
 *
 * @param[in]   data   BIT stream data to be sent
 * @param[in]   bits   The length of the bit stream to be sent
 */
void nfc_tag_14a_tx_bits(uint8_t *data, uint32_t bits) {
    memcpy(m_nfc_tx_buffer, data, (bits / 8) + (bits % 8 > 0 ? 1 : 0));
    nfc_tag_14a_tx_bits_direct(bits);
}

/**@brief The function of sending n bits is implemented, and this implementation is automatically sent SOF
 *
 * @param[in]   data   BIT data to be sent
 * @param[in]   bits   To send a few bites
 */
void nfc_tag_14a_tx_nbit(uint8_t data, uint32_t bits) {
    m_is_responded = true;
    m_nfc_tx_buffer[0] = data;
    NFC_14A_TX_BITS_CORE(bits, NRF_NFCT_FRAME_DELAY_MODE_WINDOWGRID);
}

void nfc_tag_14a_set_frame_delay_max(uint32_t max_ticks) {
    nrf_nfct_frame_delay_max_set(max_ticks);
}

void nfc_tag_14a_set_tx_delay_us(uint16_t delay_us) {
    m_tx_delay_us = delay_us;
}

/**
 * 14A monitoring the packaging function of data processing from PCD
 */
void nfc_tag_14a_data_process(uint8_t *p_data) {
    // Compute the number of bits currently received
    uint16_t szDataBits = (NRF_NFCT->RXD.AMOUNT & (NFCT_RXD_AMOUNT_RXDATABITS_Msk | NFCT_RXD_AMOUNT_RXDATABYTES_Msk));
    // The resource that may be used in anti -collision
    nfc_tag_14a_coll_res_reference_t *auto_coll_res = m_tag_handler.get_coll_res != NULL ? m_tag_handler.get_coll_res() : NULL;

    // I don't know why, here the CPU must run empty for a period of time before the data can be received normally.
    // If you have any problems with the receiving data, please try to restore this. This is a problem found in 2021, but it disappeared again in 2022
    // It may be due to the update of the SDK version
    // for (int i = 0; i < 88; i++) __NOP();

    // Be sure to ensure that the received data is correct.IntersectionIntersection
    if (0 == szDataBits || (szDataBits > (MAX_NFC_RX_BUFFER_SIZE * 8))) {
        // NRF_LOG_INFO("Invalid size: %d\n", szDataBits);
        // If there are abnormal data received, we skip it directly without processing,
        // Because of this error receiving event caused by this possible interference
        return;
    }

    /* Sniff hook - fire before any tag response logic */
    if (m_sniff_cb != NULL) {
        m_sniff_cb(p_data, szDataBits);
    }
    timed_sniff_frame(p_data, szDataBits, false);
    // Unpack ISO14443-A byte frames and verify odd parity on unencrypted frames.
#if !NFC_TAG_14A_RX_PARITY_AUTO_DEL_ENABLE
    if (szDataBits >= 9) {
        uint16_t rawBits = szDataBits;
        if (m_rx_stream_cb != NULL) {
            // m_rx_stream_cb already unwrapped, checked encrypted parity, and decrypted into m_rx_pre_cache.
            szDataBits = (uint16_t)(rawBits - (rawBits / 9u));
        } else {
            bool is_proprietary = (m_tag_state_14a == NFC_TAG_STATE_14A_PROPRIETARY);
            static uint8_t rx_par[MAX_NFC_RX_BUFFER_SIZE];
            szDataBits = nfc_tag_14a_unwrap_frame(p_data, rawBits, p_data, is_proprietary ? NULL : rx_par);
            if (!is_proprietary) {
                uint16_t whole_bytes = rawBits / 9u;
                for (uint16_t i = 0; i < whole_bytes; i++) {
                    if (rx_par[i] != oddparity8(p_data[i])) {
                        if (m_tag_state_14a == NFC_TAG_STATE_14A_READY || m_tag_state_14a == NFC_TAG_STATE_14A_ACTIVE) {
                            if (m_tag_handler.cb_reset != NULL) {
                                m_tag_handler.cb_reset();
                            }
                            m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
                        }
                        return;
                    }
                }
            }
        }
    }
#endif

    // Start processing the received data, if it is a special frame, you can hand over the data to this link
    if (szDataBits <= 8) {
        // We may receive a Wupa or REQA instruction, or other special instructions
        bool isREQA = (p_data[0] == NFC_TAG_14A_CMD_REQA);
        bool isWUPA = (p_data[0] == NFC_TAG_14A_CMD_WUPA);
        // The trigger conditions are: REQA response in non -Halt mode
        // Temporary through: Wupa response in non -choice state, no matter what state is in the state, you can use the Wupa instruction to wake up
        if ((szDataBits == 7) && ((isREQA && m_tag_state_14a != NFC_TAG_STATE_14A_HALTED) || isWUPA) && m_tag_state_14a != NFC_TAG_STATE_14A_PROPRIETARY) {
            // In READY state, repeated REQA/WUPA resets silently to IDLE (matches MF3.2).
            // In unauthenticated ACTIVE state, reset internal state and respond with ATQA immediately.
            if (m_tag_state_14a == NFC_TAG_STATE_14A_READY) {
                nfc_tag_14a_clear_rx_stream_cb();
                if (m_tag_handler.cb_reset != NULL) {
                    m_tag_handler.cb_reset();
                }
                m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
                return;
            }
            // The receiver of the 14A communication is notified, the internal state machine is reset
            if (m_tag_handler.cb_reset != NULL) {
                m_tag_handler.cb_reset();
            }
            // Only in the case that can provide anti -collision resources,
            if (auto_coll_res != NULL) {
                // The status machine is set to the preparation state, and the next operation is to enter the card selection link
                m_tag_state_14a = NFC_TAG_STATE_14A_READY;
                if (!m_sniff_passive) {
                    // After receiving the WUPA or REQA instruction, we need to reply to ATQA
                    nfc_tag_14a_tx_bytes(auto_coll_res->atqa, 2, false);
                    // NRF_LOG_INFO("ATQA reply: %02x%02x", auto_coll_res->atqa[0], auto_coll_res->atqa[1]);
                }
            } else {
                m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
                NRF_LOG_INFO("Auto anti-collision resource no exists.");
            }
            return;
        } else {
            // TODOHere you can match some other instructions, call back some registered processing functions to handle this logic separately
            // Normal communication process will not have N bits of frames, because it is the anti -conflict frame used in the 14A protocol for BIT
            // So you can handle this protocol frame separately here to realize the tag similar to the UID back door card (Chinese Magic)
            // In proprietary mode the emulator handles REQA/WUPA as part of its probe sequence.
            if (m_tag_handler.cb_state != NULL) {
                // If the 7bit processor is registered and successfully processed this command, the state machine update is completed
                m_tag_handler.cb_state(p_data, szDataBits);
            }
            // Any unhandled short/glitch frame in READY resets to IDLE (matches MF3.2).
            if (m_tag_state_14a == NFC_TAG_STATE_14A_READY) {
                if (m_tag_handler.cb_reset != NULL) {
                    m_tag_handler.cb_reset();
                }
                m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
            }
            return;
        }
        return;
    }
    //Make corresponding treatment according to the status of the current card
    switch (m_tag_state_14a) {
        // If you do not handle any tasks in the idle state and the dormant state, let the news from the stars go with the wind ~
        case NFC_TAG_STATE_14A_IDLE:
        case NFC_TAG_STATE_14A_HALTED: {
            break;
        }
        // Preparation status, processing news related to anti -collision
        case NFC_TAG_STATE_14A_READY: {
            static uint8_t uid[5] = { 0x00 };
            nfc_tag_14a_cascade_level_t level;
            // Extract cascade level
            if (szDataBits >= 16) {
                // Matching grade joint instructions
                switch (p_data[0]) {
                    case NFC_TAG_14A_CMD_ANTICOLL_OR_SELECT_1:
                        level = NFC_TAG_14A_CASCADE_LEVEL_1;
                        break;
                    case NFC_TAG_14A_CMD_ANTICOLL_OR_SELECT_2:
                        level = NFC_TAG_14A_CASCADE_LEVEL_2;
                        break;
                    case NFC_TAG_14A_CMD_ANTICOLL_OR_SELECT_3:
                        level = NFC_TAG_14A_CASCADE_LEVEL_3;
                        break;
                    case NFC_TAG_14A_CMD_HALT:
                        if (p_data[1] == 0x00) {
                            m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
                        }
                        return;
                    default: {
                        // After receiving the wrong level instruction, directly reset the status machine
                        NRF_LOG_INFO("[MFEMUL_SELECT] Incorrect cascade level received: %02x", p_data[0]);
                        m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
                        return;
                    }
                }
                // Match the length of UID and prepare for the return data of UID
                switch (*auto_coll_res->size) {
                    case NFC_TAG_14A_UID_SINGLE_SIZE: {
                        if (level == NFC_TAG_14A_CASCADE_LEVEL_1) {    // The first level, only once
                            // The 4 -byte label can only be connected at most at one time
                            memcpy(uid, auto_coll_res->uid, 4);
                        } else {    // 4 -byte cards can never perform second -level coupons
                            m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
                            return;
                        }
                        break;
                    }
                    case NFC_TAG_14A_UID_DOUBLE_SIZE: {
                        if (level == NFC_TAG_14A_CASCADE_LEVEL_1) {    //At the first time, there is one left
                            uid[0] = NFC_TAG_14A_CASCADE_CT;
                            uid[1] = auto_coll_res->uid[0];
                            uid[2] = auto_coll_res->uid[1];
                            uid[3] = auto_coll_res->uid[2];
                        } else if (level == NFC_TAG_14A_CASCADE_LEVEL_2) {  //The second level is complete
                            memcpy(uid, auto_coll_res->uid + 3, 4);
                        } else {    //The 7 -byte card can never perform the third level
                            m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
                            return;
                        }
                        break;
                    }
                    case NFC_TAG_14A_UID_TRIPLE_SIZE: {
                        if (level == NFC_TAG_14A_CASCADE_LEVEL_1) {    // At the first level, there are two left
                            uid[0] = NFC_TAG_14A_CASCADE_CT;
                            uid[1] = auto_coll_res->uid[0];
                            uid[2] = auto_coll_res->uid[1];
                            uid[3] = auto_coll_res->uid[2];
                        } else if (level == NFC_TAG_14A_CASCADE_LEVEL_2) {  // The second level, there is still the remaining first -level joint
                            uid[0] = NFC_TAG_14A_CASCADE_CT;
                            uid[1] = auto_coll_res->uid[3];
                            uid[2] = auto_coll_res->uid[4];
                            uid[3] = auto_coll_res->uid[5];
                        } else {    // The last step of the 10 -byte card
                            memcpy(uid, auto_coll_res->uid + 6, 4);
                        }
                        break;
                    }
                }
                // BCC calculation, complete the final anti -collision data preparation
                nfc_tag_14a_append_bcc(uid, 4);
            } else {
                // Receive the grade joint instructions of the error length, reset the status machine
                m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
                return;
            }
            // Incoming ANTICOLLISION for any cascade level (byte-aligned NVB 0x20..0x60)
            if (p_data[1] >= 0x20 && p_data[1] <= 0x60 && (p_data[1] & 0x0F) == 0) {
                uint8_t prefix_bytes = (p_data[1] >> 4) - 2u;
                if (szDataBits == (uint16_t)(2u + prefix_bytes) * 8u &&
                    memcmp(&p_data[2], uid, prefix_bytes) == 0) {
                    if (!m_sniff_passive) {
                        nfc_tag_14a_tx_bytes(&uid[prefix_bytes], 5u - prefix_bytes, false);
                    }
                    break;
                }
            }
            // Incoming SELECT CLx for any cascade level (verify UID + BCC + CRC)
            if (szDataBits == 72 && p_data[1] == 0x70) {
                if (memcmp(&p_data[2], uid, 5) == 0 && nfc_tag_14a_checks_crc(p_data, 9)) {
                    bool cl_finished = (*auto_coll_res->size == NFC_TAG_14A_UID_SINGLE_SIZE && level == NFC_TAG_14A_CASCADE_LEVEL_1) ||
                                       (*auto_coll_res->size == NFC_TAG_14A_UID_DOUBLE_SIZE && level == NFC_TAG_14A_CASCADE_LEVEL_2) ||
                                       (*auto_coll_res->size == NFC_TAG_14A_UID_TRIPLE_SIZE && level == NFC_TAG_14A_CASCADE_LEVEL_3);
                    // NRF_LOG_INFO("SELECT CLx %02x%02x%02x%02x received\n", p_data[2], p_data[3], p_data[4], p_data[5]);
                    if (cl_finished) {
                        // NRF_LOG_INFO("[MFEMUL_SELECT] m_tag_state_14a = MFEMUL_WORK");
                        m_tag_state_14a = NFC_TAG_STATE_14A_ACTIVE;
                        if (!m_sniff_passive) {
                            nfc_tag_14a_tx_bytes(auto_coll_res->sak, 1, true);
                        }
                    } else {
                        // It is necessary to continue the level, so we need to respond to a data that marks the incomplete UID in SAK
                        if (!m_sniff_passive) {
                            nfc_tag_14a_tx_bytes(m_uid_incomplete_sak, 3, false);
                        }
                    }
                } else {
                    // IDLE, not our UID/BCC or bad CRC
                    m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
                    // NRF_LOG_INFO("[MFEMUL_SELECT] m_tag_state_14a = MFEMUL_IDLE");
                }
                break;
            }
            // Unknown selection procedure
            m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
            // NRF_LOG_INFO("[MFEMUL_SELECT] Unknown selection procedure");
            break;
        }
        // Activation status, re-post processing of any message
        case NFC_TAG_STATE_14A_ACTIVE: {
            // You need to judge whether you have received instructions that need to be handled directly without forwarding
            if (szDataBits == 32) {
                // Halt instruction
                if (p_data[0] == NFC_TAG_14A_CMD_HALT && p_data[1] == 0x00 && p_data[2] == 0x57 && p_data[3] == 0xCD) {
                    // Set the status machine to the suspension state, and then wait for the next round of communication
                    m_tag_state_14a = NFC_TAG_STATE_14A_HALTED;
                    return;
                }
                // RATS instruction
                if (p_data[0] == NFC_TAG_14A_CMD_RATS && nfc_tag_14a_checks_crc(p_data, 4)) {
                    if (auto_coll_res != NULL && auto_coll_res->ats->length > 0) {
                        // Reset T=CL layer state for the new session
                        if (m_tag_handler.cb_reset != NULL) {
                            m_tag_handler.cb_reset();
                        }
                        // Take out FSD and return according to the maximum FSD
                        uint8_t fsd = ats_fsdi_table[p_data[1] >> 4 & 0x0F] - 2;
                        // If the FSD is larger than the set of ATS, then returns normal ATS data, otherwise the data of the FSD limited length will be returned
                        uint8_t len = fsd >= auto_coll_res->ats->length ? auto_coll_res->ats->length : fsd;
                        // Back to ATS data according to FSD, FSD is the largest frame size supported by PCD. After removing CRC, it is the actual data frame size support
                        nfc_tag_14a_tx_bytes(auto_coll_res->ats->data, len, true);
                        return;
                    }
                    // No ATS configured (e.g. MIFARE Classic / MF3.2): let the tag handler respond.
                }
            }
            // No processing is successful, it may be some other data. You need to re-post processing
            if (m_tag_handler.cb_state != NULL) {    //Activation status, transfer the message to other registered processor processing
                m_tag_handler.cb_state(p_data, szDataBits);
            }
            break;
        }
        case NFC_TAG_STATE_14A_PROPRIETARY: {
            if (m_tag_handler.cb_state != NULL) {
                m_tag_handler.cb_state(p_data, szDataBits);
            } else {
                m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
            }
            break;
        }
    }
}

// Copy from nrf_nfct.c and modified for nrf52840 adapted(no verify on nrf52832)
static inline void nrf_nfct_reset(void) {
    uint32_t fdm;
    uint32_t int_enabled;

    // Save parameter settings before the reset of the NFCT peripheral.
    fdm         = nrf_nfct_frame_delay_max_get();
    int_enabled = nrf_nfct_int_enable_get();

    // Reset the NFCT peripheral.
    *(volatile uint32_t *)0x40005FFC = 0;
    *(volatile uint32_t *)0x40005FFC;
    *(volatile uint32_t *)0x40005FFC = 1;

    // Restore parameter settings after the reset of the NFCT peripheral.
    nrf_nfct_frame_delay_max_set(fdm);

    // Use Window Grid frame delay mode.
    nrf_nfct_frame_delay_mode_set(NRF_NFCT_FRAME_DELAY_MODE_WINDOWGRID);

    /* Use SDD00001 per ISO14443-3 standard.
     * Note: SDD00100 was previously used for Windows Phone compatibility
     * but breaks standard readers (including Proxmark3). SDD00001 is correct. */
    nrf_nfct_sensres_bit_frame_sdd_set(NRF_NFCT_SENSRES_BIT_FRAME_SDD_00001);

    // Restore interrupts.
    nrf_nfct_int_enable(int_enabled);

    // Disable interrupts associated with data exchange.
    nrf_nfct_int_disable(NRF_NFCT_INT_RXFRAMESTART_MASK |
                         NRF_NFCT_INT_RXFRAMEEND_MASK   |
                         NRF_NFCT_INT_RXERROR_MASK      |
                         NRF_NFCT_INT_TXFRAMESTART_MASK |
                         NRF_NFCT_INT_TXFRAMEEND_MASK);

    // Re-enter SENSE immediately so NFCT does not remain disabled until m_nfc_close_timer expires.
    nrf_nfct_task_trigger(NRF_NFCT_TASK_SENSE);
}

static inline void nfc_fdt_reset(void) {
    // STOP TX
    *(volatile uint32_t *)0x40005010 = 0x01;
    // Keep FRAMEDELAYMAX extended so subsequent commands with ms-scale ACK delays
    // (e.g. CMD_TRANSFER after a silent value operand) do not trigger FRAMEDELAYTIMEOUT.
    m_tx_delay_us = 0;
    nrf_nfct_frame_delay_max_set(NFC_14A_FDT_MAX_EXTENDED);
}

extern bool g_usb_led_marquee_enable;

/**
 * 14A incident callback function
 */
void nfc_tag_14a_event_callback(nrfx_nfct_evt_t const *p_event) {
    // Select action to process.
    switch (p_event->evt_id) {
        case NRFX_NFCT_EVT_FIELD_DETECTED: {
            sleep_timer_stop();

            // Hold 64 MHz HFXO while an HF field is present so NFCT FDT timing stays accurate
            // even on HF-only slots (nrfx_nfct delays ACTIVATE by 1 ms, ample time for HFXO lock).
            nfc_14a_hfclk_request();

            m_is_responded = false;
            g_is_tag_emulating = true;
            g_usb_led_marquee_enable = false;

            set_slot_light_color(RGB_GREEN);
            TAG_FIELD_LED_ON()

            NRF_LOG_INFO("HF FIELD DETECTED");

            //Turn off the automatic anti -collision, MCU management all the interaction process, and then enable the NFC peripherals so that Io can be performed after enable
            // 20221108 Fix the different enable switching process of NRF52840 and NRF52832
#if defined(NRF52833_XXAA) || defined(NRF52840_XXAA)
            nrfx_nfct_autocolres_disable();
            nrfx_nfct_state_force(NRFX_NFCT_STATE_ACTIVATED);
#else
            (*(uint32_t *)(0x4000559C)) |= (0x1UL);   // == nrfx_nfct_autocolres_disable();
            NRF_NFCT->TASKS_ACTIVATE = 1;
#endif

            //Directly enable receiving
            NRFX_NFCT_RX_BYTES
            break;
        }
        case NRFX_NFCT_EVT_FIELD_LOST: {
            nfc_tag_14a_clear_rx_stream_cb();
            g_is_tag_emulating = false;
            // call sleep_timer_start *after* unsetting g_is_tag_emulating
            sleep_timer_start(settings_get_sleep_timeout());

            nfc_14a_hfclk_release();

            TAG_FIELD_LED_OFF()
            m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
            if (m_tag_handler.cb_reset != NULL) {
                m_tag_handler.cb_reset();
            }

            if (reset_if_field_lost || m_is_responded) {
                // Reset NFCT if configured or if a started TX never completed (TX_FRAMEEND did not fire),
                // preventing the nRF52840 NFCT peripheral from remaining stuck echoing RX bytes.
                m_is_responded = false;
                nrf_nfct_reset();
            }

            NRF_LOG_INFO("HF FIELD LOST");
            break;
        }
        case NRFX_NFCT_EVT_TX_FRAMESTART: {
            // NRF_LOG_INFO("TX start.\n");
            break;
        }
        case NRFX_NFCT_EVT_TX_FRAMEEND: {
            // NRF_LOG_INFO("TX end.\n");

            if (m_tx_sniff_cb != NULL) {
                uint32_t amt = NRF_NFCT->TXD.AMOUNT & (NFCT_TXD_AMOUNT_TXDATABYTES_Msk | NFCT_TXD_AMOUNT_TXDATABITS_Msk);
                uint16_t tx_bytes = (amt >> NFCT_TXD_AMOUNT_TXDATABYTES_Pos)
                                    & (NFCT_TXD_AMOUNT_TXDATABYTES_Msk >> NFCT_TXD_AMOUNT_TXDATABYTES_Pos);
                if (amt > 0 && tx_bytes <= MAX_NFC_TX_BUFFER_SIZE) {
                    m_tx_sniff_cb(m_nfc_tx_buffer, amt);
                }
            }
            m_is_responded = false;
            uint32_t bits = NRF_NFCT->TXD.AMOUNT;
            if (bits > 0 && bits <= MAX_NFC_TX_BUFFER_SIZE * 8) {
                timed_sniff_frame(m_nfc_tx_buffer, (uint16_t)bits, true);
            }
            // After the transmission is over, you need to be able to receive it
            NRFX_NFCT_RX_BYTES
            break;
        }
        case NRFX_NFCT_EVT_RX_FRAMEEND: {
            set_slot_light_color(RGB_GREEN);
            TAG_FIELD_LED_ON()

            // NRF_LOG_INFO("RX FRAMEEND.\n");
            // TODO Remember a bug, if you do not reply to the message after receiving the message, you need to manually enable you
            //   Otherwise, the nrfx_nfct_evt_tx_frameend conditions above will not be triggered, and nrfx_nfct_rx_bytes will not be called
            // All the next communication will have problems. How can I play if there is a problem? Play an egg.
            m_is_responded = false;
            m_tx_delay_us = 0;
            uint16_t final_raw_bits = (uint16_t)(NRF_NFCT->RXD.AMOUNT &
                                       (NFCT_RXD_AMOUNT_RXDATABITS_Msk | NFCT_RXD_AMOUNT_RXDATABYTES_Msk));
            // Reject spurious/overflow RX_FRAMEEND lengths (e.g. 0x0FFF on nRF52840 NFCT) before touching
            // Crypto1 / RX stream state, otherwise they advance LFSR and poison subsequent frames.
            // If an RX framing error/empty pulse lands in READY, drop back to IDLE like MF3.2.
            if (final_raw_bits == 0 || final_raw_bits > (MAX_NFC_RX_BUFFER_SIZE * 8u)) {
                if (m_tag_state_14a == NFC_TAG_STATE_14A_READY && p_event->params.rx_frameend.rx_status != 0) {
                    if (m_tag_handler.cb_reset != NULL) {
                        m_tag_handler.cb_reset();
                    }
                    m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
                }
                nfc_fdt_reset();
                NRFX_NFCT_RX_BYTES
                break;
            }
            // Stop the streaming TIMER and fire the final raw-bit callback
            if (m_rx_stream_cb != NULL) {
#if NFC_14A_RX_STREAM_TIMER_ENABLE
                nfc_tag_14a_rx_stream_stop_timer();
#endif
                m_rx_stream_cb(m_nfc_rx_buffer, final_raw_bits, true);
            }
            // One more layer of pressure stack, but it seems to have little effect on performance
            // This function processes the data sent by the card reader, and then read that you don't need to reply to the card reader. If you need it, reply
            // Don't reply if you don't need it, it makes sense, right?This is science.
            nfc_tag_14a_data_process(m_nfc_rx_buffer);
            // The above prompt tells us that when we do not need to reply to the card reader, we need to manually enable it
            if (!m_is_responded) {
                nfc_fdt_reset();
                NRFX_NFCT_RX_BYTES
            }
            break;
        }
        case NRFX_NFCT_EVT_ERROR: {
            // According to the error reasons, the log prints to help the development of the possibilities during development
            switch (p_event->params.error.reason) {
                case NRFX_NFCT_ERROR_FRAMEDELAYTIMEOUT: {
                    //If we respond to the label in the communication window, but we did not respond in time, then we need to make an error printing
                    // If this error appears very frequently, it may be that the MCU processing speed does not keep up. At this time, the developer needs to optimize the code
                    if (m_is_responded) {
                        NRF_LOG_ERROR("NRFX_NFCT_ERROR_FRAMEDELAYTIMEOUT: %d", m_tag_state_14a);
                    }
                    break;
                }
                case NRFX_NFCT_ERROR_NUM: {
                    // Standalone NFCT RXERROR (framing/glitch without RXFRAMEEND): drop READY/active RX to IDLE.
                    if (m_tag_state_14a == NFC_TAG_STATE_14A_READY) {
                        if (m_tag_handler.cb_reset != NULL) {
                            m_tag_handler.cb_reset();
                        }
                        m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
                    }
                    nfc_fdt_reset();
                    NRFX_NFCT_RX_BYTES
                    NRF_LOG_ERROR("NRFX_NFCT_ERROR_NUM");
                    break;
                }
            }
            break;
        }
        default: {
            NRF_LOG_INFO("No NFCT Event processor: %d\n", p_event->evt_id);
            break;
        }
    }
}

/**
 * The 14A status machine update function, which can set the 14A label to the specified state
 * @param state New state
 */
void nfc_tag_14a_set_state(nfc_tag_14a_state_t state) {
    m_tag_state_14a = state;
}
nfc_tag_14a_state_t nfc_tag_14a_get_state(void) {
    return m_tag_state_14a;
}

/**
 * 14A processor registration function
 * @param handler Processor handle
 */
void nfc_tag_14a_set_handler(nfc_tag_14a_handler_t *handler) {
    if (handler != NULL) {
        nfc_tag_14a_rx_stream_release();
        // Take it directly to the implementation of the introduction to our global object
        m_tag_handler.cb_reset = handler->cb_reset;
        m_tag_handler.cb_state = handler->cb_state;
        m_tag_handler.get_coll_res = handler->get_coll_res;
    }
}

static enum  {
    NFC_SENSE_STATE_NONE,
    NFC_SENSE_STATE_DISABLE,
    NFC_SENSE_STATE_ENABLE,
} m_nfc_sense_state = NFC_SENSE_STATE_NONE;

/**
 * 14A field sensing enable and closed capacity to implement functions
 * @param enable Whether to make the field induction
 */
void nfc_tag_14a_sense_switch(bool enable) {
    if (m_nfc_sense_state == NFC_SENSE_STATE_NONE || m_nfc_sense_state == NFC_SENSE_STATE_DISABLE) {
        if (enable) {
            m_nfc_sense_state = NFC_SENSE_STATE_ENABLE;
            // Initialized interrupt event and callback
            nrfx_nfct_config_t nnct = { .rxtx_int_mask = (uint32_t)0xFFFFFFFF, .cb = nfc_tag_14a_event_callback };
            if (nrfx_nfct_init(&nnct) != NRFX_SUCCESS) {
                NRF_LOG_INFO("Cannot setup NFC!");
            }
            // Starting field sensing
            nrfx_nfct_enable();
        }
    } else {
        if (!enable) {
            m_nfc_sense_state = NFC_SENSE_STATE_DISABLE;
            //Directly anti -initialization NFC peripherals can turn off NFC field induction
            // SDK inside us to call us nrfx_nfct_disable
            nrfx_nfct_uninit();
            nfc_tag_14a_rx_stream_release();
            m_is_responded = false;
            nfc_14a_hfclk_release();
        }
    }
}

bool is_valid_uid_size(uint8_t uid_length) {
    return uid_length == NFC_TAG_14A_UID_SINGLE_SIZE ||
           uid_length == NFC_TAG_14A_UID_DOUBLE_SIZE ||
           uid_length == NFC_TAG_14A_UID_TRIPLE_SIZE;
}

void nfc_tag_14a_set_reset_enable(bool enable) {
    reset_if_field_lost = enable;
}

bool nfc_tag_14a_is_reset_enable() {
    return reset_if_field_lost;
}
