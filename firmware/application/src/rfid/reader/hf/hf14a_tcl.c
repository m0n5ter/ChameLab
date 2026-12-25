#include "hf14a_tcl.h"
#include "app_status.h"
#include <string.h>

#define PCB_IBLOCK_MASK     0xC0u
#define PCB_IBLOCK_VAL      0x00u
#define PCB_RBLOCK_MASK     0xC0u
#define PCB_RBLOCK_VAL      0x80u
#define PCB_SBLOCK_MASK     0xC0u
#define PCB_SBLOCK_VAL      0xC0u

#define PCB_BLOCK_NUM       0x01u
#define PCB_CID_FOLLOWING   0x08u
#define PCB_NAD_FOLLOWING   0x04u
#define PCB_CHAIN           0x10u
#define PCB_RBLOCK_NAK      0x10u
#define PCB_SBLOCK_WTX_MASK 0xF7u
#define PCB_SBLOCK_WTX_VAL  0xF2u
#define PCB_SBLOCK_DESELECT 0xC2u

static const uint16_t k_fsc_table[9] = {
    16u, 24u, 32u, 40u, 48u, 64u, 96u, 128u, 256u
};

uint16_t hf14a_tcl_parse_fsc(const uint8_t *ats, uint8_t ats_len) {
    if (ats == NULL || ats_len < 2u) {
        return 32u;
    }
    uint8_t fsci = ats[1] & 0x0Fu;
    if (fsci > 8u) {
        fsci = 8u;
    }
    return k_fsc_table[fsci];
}

void hf14a_tcl_init(hf14a_tcl_state_t *state, const uint8_t *ats, uint8_t ats_len, uint16_t hw_tx_max) {
    state->block_num = 0u;
    state->fsc = hf14a_tcl_parse_fsc(ats, ats_len);

    uint16_t effective_tx = state->fsc;
    if (hw_tx_max > 0u && effective_tx > hw_tx_max) {
        effective_tx = hw_tx_max;
    }
    if (effective_tx <= 3u) {
        state->max_tx_inf = 1u;
    } else {
        state->max_tx_inf = effective_tx - 3u;
    }
}

static bool verify_frame_crc(const uint8_t *frame, uint16_t len, hf14a_tcl_crc_fn crc_fn) {
    if (len < 3u) {
        return false;
    }
    uint8_t crc[2];
    crc_fn(frame, len - 2u, crc);
    return frame[len - 2u] == crc[0] && frame[len - 1u] == crc[1];
}

static uint16_t wtx_timeout_ms(uint8_t wtxm) {
    uint8_t mult = wtxm & 0x3Fu;
    if (mult == 0u) {
        mult = 1u;
    }
    uint32_t ms = (uint32_t)HF14A_TCL_DEFAULT_TIMEOUT * (uint32_t)mult;
    if (ms > HF14A_TCL_MAX_TIMEOUT) {
        ms = HF14A_TCL_MAX_TIMEOUT;
    }
    return (uint16_t)ms;
}

static uint8_t send_frame_with_wtx(
    hf14a_tcl_transceive_fn xfer,
    hf14a_tcl_crc_fn crc_fn,
    void *ctx,
    const uint8_t *tx_frame, uint8_t tx_len,
    uint8_t *rx_buf, uint16_t rx_max, uint16_t *rx_len,
    uint16_t *wtx_count) {
    uint8_t status = xfer(ctx, tx_frame, tx_len, rx_buf, rx_max, rx_len, HF14A_TCL_DEFAULT_TIMEOUT);
    while (status == STATUS_HF_TAG_OK) {
        if (!verify_frame_crc(rx_buf, *rx_len, crc_fn)) {
            return STATUS_HF_ERR_CRC;
        }
        uint8_t pcb = rx_buf[0];
        if ((pcb & PCB_SBLOCK_WTX_MASK) == PCB_SBLOCK_WTX_VAL) {
            if (*rx_len < 4u) {
                return STATUS_HF_ERR_STAT;
            }
            if (*wtx_count >= HF14A_TCL_MAX_WTX_COUNT) {
                return STATUS_HF_ERR_STAT;
            }
            (*wtx_count)++;
            uint8_t wtx_resp[5];
            uint8_t pos = 0u;
            wtx_resp[pos++] = pcb;
            if ((pcb & PCB_CID_FOLLOWING) != 0u) {
                if (*rx_len < 5u) {
                    return STATUS_HF_ERR_STAT;
                }
                wtx_resp[pos++] = rx_buf[1];
                wtx_resp[pos++] = rx_buf[2] & 0x3Fu;
            } else {
                wtx_resp[pos++] = rx_buf[1] & 0x3Fu;
            }
            uint8_t wtxm = wtx_resp[pos - 1u];
            uint8_t crc[2];
            crc_fn(wtx_resp, pos, crc);
            wtx_resp[pos++] = crc[0];
            wtx_resp[pos++] = crc[1];
            status = xfer(ctx, wtx_resp, pos, rx_buf, rx_max, rx_len, wtx_timeout_ms(wtxm));
            continue;
        }
        return STATUS_HF_TAG_OK;
    }
    return status;
}

uint8_t hf14a_tcl_transceive(
    hf14a_tcl_state_t *state,
    hf14a_tcl_transceive_fn xfer,
    hf14a_tcl_crc_fn crc_fn,
    void *ctx,
    const uint8_t *apdu, uint16_t apdu_len,
    uint8_t *resp, uint16_t resp_max, uint16_t *resp_len) {
    if (state == NULL || xfer == NULL || crc_fn == NULL ||
        apdu == NULL || apdu_len == 0u || resp == NULL || resp_len == NULL) {
        return STATUS_PAR_ERR;
    }

    *resp_len = 0u;
    uint16_t max_inf = state->max_tx_inf;
    if (max_inf == 0u || max_inf > (HF14A_TCL_RC522_FIFO_MAX - 3u)) {
        max_inf = HF14A_TCL_RC522_FIFO_MAX - 3u;
    }

    uint8_t tx_buf[HF14A_TCL_RC522_FIFO_MAX];
    uint8_t rx_buf[270];
    uint16_t rx_len = 0u;
    uint16_t wtx_count = 0u;

    /* 1. Transmit APDU (using PCD->PICC chaining if apdu_len > max_inf). */
    uint16_t offset = 0u;
    while (offset < apdu_len) {
        uint16_t remaining = apdu_len - offset;
        bool chaining = remaining > max_inf;
        uint8_t chunk = chaining ? (uint8_t)max_inf : (uint8_t)remaining;

        tx_buf[0] = (uint8_t)(0x02u | (chaining ? PCB_CHAIN : 0u) | (state->block_num & PCB_BLOCK_NUM));
        memcpy(&tx_buf[1], &apdu[offset], chunk);
        uint8_t crc[2];
        crc_fn(tx_buf, (uint16_t)(chunk + 1u), crc);
        tx_buf[chunk + 1u] = crc[0];
        tx_buf[chunk + 2u] = crc[1];
        uint8_t frame_len = (uint8_t)(chunk + 3u);

        uint8_t status = STATUS_HF_ERR_STAT;
        bool acked = false;
        for (uint8_t attempt = 0u; attempt <= HF14A_TCL_MAX_RETRIES; attempt++) {
            status = send_frame_with_wtx(
                xfer, crc_fn, ctx,
                tx_buf, frame_len,
                rx_buf, sizeof(rx_buf), &rx_len,
                &wtx_count);

            if (status != STATUS_HF_TAG_OK) {
                if (attempt < HF14A_TCL_MAX_RETRIES) {
                    continue;
                }
                return status;
            }

            uint8_t rpcb = rx_buf[0];
            if (chaining) {
                /* Expect R(ACK) with matching block number. */
                if ((rpcb & PCB_RBLOCK_MASK) == PCB_RBLOCK_VAL &&
                    (rpcb & PCB_RBLOCK_NAK) == 0u &&
                    (rpcb & PCB_BLOCK_NUM) == (state->block_num & PCB_BLOCK_NUM)) {
                    state->block_num ^= 1u;
                    acked = true;
                    break;
                }
                /* R(NAK) or wrong block number: retry current I-block. */
                status = STATUS_HF_ERR_STAT;
                continue;
            } else {
                /* Final I-block: expect an I-block response (or retry on R(NAK)). */
                if ((rpcb & PCB_RBLOCK_MASK) == PCB_RBLOCK_VAL &&
                    (rpcb & PCB_RBLOCK_NAK) != 0u &&
                    (rpcb & PCB_BLOCK_NUM) == (state->block_num & PCB_BLOCK_NUM)) {
                    status = STATUS_HF_ERR_STAT;
                    continue;
                }
                acked = true;
                break;
            }
        }

        if (!acked) {
            return status;
        }
        offset += chunk;
    }

    /* 2. Receive response I-block(s), handling PICC->PCD chaining. */
    uint16_t out_len = 0u;
    for (uint16_t block_idx = 0u; block_idx < HF14A_TCL_MAX_CHAIN_BLOCKS; block_idx++) {
        uint8_t rpcb = rx_buf[0];
        if ((rpcb & PCB_IBLOCK_MASK) != PCB_IBLOCK_VAL) {
            return STATUS_HF_ERR_STAT;
        }
        if ((rpcb & PCB_BLOCK_NUM) != (state->block_num & PCB_BLOCK_NUM)) {
            return STATUS_HF_ERR_STAT;
        }

        uint8_t hdr_len = 1u;
        if ((rpcb & PCB_CID_FOLLOWING) != 0u) hdr_len++;
        if ((rpcb & PCB_NAD_FOLLOWING) != 0u) hdr_len++;
        if (rx_len < (uint16_t)(hdr_len + 2u)) {
            return STATUS_HF_ERR_STAT;
        }

        uint16_t inf_len = rx_len - hdr_len - 2u;
        if ((uint32_t)out_len + (uint32_t)inf_len > (uint32_t)resp_max) {
            return STATUS_MEM_ERR;
        }
        if (inf_len > 0u) {
            memcpy(&resp[out_len], &rx_buf[hdr_len], inf_len);
            out_len += inf_len;
        }

        /* Rule B: valid I-block with matching block number toggles PCD block number. */
        state->block_num ^= 1u;

        if ((rpcb & PCB_CHAIN) == 0u) {
            *resp_len = out_len;
            return STATUS_HF_TAG_OK;
        }

        /* Send R(ACK) with the new block number to request the next chained I-block. */
        uint8_t rack[3];
        rack[0] = (uint8_t)(0xA2u | (state->block_num & PCB_BLOCK_NUM));
        uint8_t crc[2];
        crc_fn(rack, 1u, crc);
        rack[1] = crc[0];
        rack[2] = crc[1];

        uint8_t status = STATUS_HF_ERR_STAT;
        bool got_next = false;
        for (uint8_t attempt = 0u; attempt <= HF14A_TCL_MAX_RETRIES; attempt++) {
            const uint8_t *req = rack;
            uint8_t rnak[3];
            if (attempt > 0u) {
                rnak[0] = (uint8_t)(0xB2u | (state->block_num & PCB_BLOCK_NUM));
                crc_fn(rnak, 1u, crc);
                rnak[1] = crc[0];
                rnak[2] = crc[1];
                req = rnak;
            }
            status = send_frame_with_wtx(
                xfer, crc_fn, ctx,
                req, 3u,
                rx_buf, sizeof(rx_buf), &rx_len,
                &wtx_count);
            if (status == STATUS_HF_TAG_OK) {
                got_next = true;
                break;
            }
        }
        if (!got_next) {
            return status;
        }
    }

    return STATUS_HF_ERR_STAT;
}

void hf14a_tcl_deselect(
    hf14a_tcl_transceive_fn xfer,
    hf14a_tcl_crc_fn crc_fn,
    void *ctx) {
    if (xfer == NULL || crc_fn == NULL) {
        return;
    }
    uint8_t frame[3];
    frame[0] = PCB_SBLOCK_DESELECT;
    uint8_t crc[2];
    crc_fn(frame, 1u, crc);
    frame[1] = crc[0];
    frame[2] = crc[1];
    uint8_t rx[16];
    uint16_t rx_len = 0u;
    (void)xfer(ctx, frame, sizeof(frame), rx, sizeof(rx), &rx_len, 50u);
}
