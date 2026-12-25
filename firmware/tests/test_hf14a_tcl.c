#include <assert.h>
#include <stdio.h>
#include <string.h>
#include "app_status.h"
#include "hf14a_tcl.h"

static void test_crc14a(const uint8_t *data, uint16_t len, uint8_t out_crc[2]) {
    uint16_t crc = 0x6363u;
    for (uint16_t i = 0; i < len; i++) {
        uint8_t b = data[i] ^ (uint8_t)(crc & 0xFFu);
        b ^= (uint8_t)(b << 4);
        crc = (uint16_t)((crc >> 8) ^ ((uint16_t)b << 8) ^ ((uint16_t)b << 3) ^ ((uint16_t)b >> 4));
    }
    out_crc[0] = (uint8_t)(crc & 0xFFu);
    out_crc[1] = (uint8_t)(crc >> 8);
}

typedef struct {
    const uint8_t *tx_expect[16];
    uint8_t        tx_expect_len[16];
    uint8_t        rx_frames[16][64];
    uint16_t       rx_lens[16];
    uint8_t        rx_status[16];
    int            count;
    int            index;
} mock_link_t;

static void mock_add_raw(mock_link_t *m, uint8_t status, const uint8_t *payload, uint16_t len, bool append_crc) {
    int i = m->count++;
    m->rx_status[i] = status;
    if (len > 0) {
        memcpy(m->rx_frames[i], payload, len);
    }
    if (append_crc && status == STATUS_HF_TAG_OK) {
        uint8_t crc[2];
        test_crc14a(m->rx_frames[i], len, crc);
        m->rx_frames[i][len] = crc[0];
        m->rx_frames[i][len + 1] = crc[1];
        m->rx_lens[i] = len + 2u;
    } else {
        m->rx_lens[i] = len;
    }
}

static uint8_t mock_xfer(
    void *ctx,
    const uint8_t *tx, uint8_t tx_len,
    uint8_t *rx, uint16_t rx_max, uint16_t *rx_len,
    uint16_t timeout_ms) {
    (void)timeout_ms;
    mock_link_t *m = (mock_link_t *)ctx;
    assert(m->index < m->count);
    int i = m->index++;
    if (m->tx_expect[i] != NULL) {
        assert(tx_len == m->tx_expect_len[i]);
        assert(memcmp(tx, m->tx_expect[i], tx_len) == 0);
    }
    uint8_t st = m->rx_status[i];
    if (st == STATUS_HF_TAG_OK) {
        assert(m->rx_lens[i] <= rx_max);
        memcpy(rx, m->rx_frames[i], m->rx_lens[i]);
        *rx_len = m->rx_lens[i];
    } else {
        *rx_len = 0;
    }
    return st;
}

static void test_fsc_parsing(void) {
    assert(hf14a_tcl_parse_fsc(NULL, 0) == 32u);
    uint8_t ats1[2] = { 0x05, 0x75 }; /* FSCI=5 -> 64 */
    assert(hf14a_tcl_parse_fsc(ats1, 2) == 64u);
    uint8_t ats2[2] = { 0x05, 0x78 }; /* FSCI=8 -> 256 */
    assert(hf14a_tcl_parse_fsc(ats2, 2) == 256u);
    uint8_t ats3[2] = { 0x05, 0x00 }; /* FSCI=0 -> 16 */
    assert(hf14a_tcl_parse_fsc(ats3, 2) == 16u);

    hf14a_tcl_state_t st;
    hf14a_tcl_init(&st, ats2, 2, 64u);
    assert(st.fsc == 256u);
    assert(st.max_tx_inf == 61u);
    hf14a_tcl_init(&st, ats3, 2, 64u);
    assert(st.fsc == 16u);
    assert(st.max_tx_inf == 13u);
}

static void test_picc_chaining_and_wtx(void) {
    hf14a_tcl_state_t st;
    uint8_t ats[2] = { 0x05, 0x75 };
    hf14a_tcl_init(&st, ats, 2, 64u);

    mock_link_t m;
    memset(&m, 0, sizeof(m));

    /* Card asks for WTX, then sends chained I(0) with 0x12, then final I(1) with 0x03. */
    uint8_t wtx[2] = { 0xF2, 0x02 };
    uint8_t blk0[4] = { 0x12, 0xAA, 0xBB, 0xCC };
    uint8_t blk1[4] = { 0x03, 0xDD, 0x91, 0x00 };
    mock_add_raw(&m, STATUS_HF_TAG_OK, wtx, sizeof(wtx), true);
    mock_add_raw(&m, STATUS_HF_TAG_OK, blk0, sizeof(blk0), true);
    mock_add_raw(&m, STATUS_HF_TAG_OK, blk1, sizeof(blk1), true);

    uint8_t apdu[5] = { 0x90, 0x60, 0x00, 0x00, 0x00 };
    uint8_t out[32];
    uint16_t out_len = 0;
    uint8_t rc = hf14a_tcl_transceive(&st, mock_xfer, test_crc14a, &m, apdu, sizeof(apdu), out, sizeof(out), &out_len);
    assert(rc == STATUS_HF_TAG_OK);
    assert(out_len == 6u);
    uint8_t expected[6] = { 0xAA, 0xBB, 0xCC, 0xDD, 0x91, 0x00 };
    assert(memcmp(out, expected, sizeof(expected)) == 0);
    assert(st.block_num == 0u); /* toggled twice: 0 -> 1 -> 0 */
    assert(m.index == m.count);
}

static void test_broken_chain_returns_error(void) {
    hf14a_tcl_state_t st;
    uint8_t ats[2] = { 0x05, 0x75 };
    hf14a_tcl_init(&st, ats, 2, 64u);

    mock_link_t m;
    memset(&m, 0, sizeof(m));
    uint8_t blk0[3] = { 0x12, 0x01, 0x02 };
    mock_add_raw(&m, STATUS_HF_TAG_OK, blk0, sizeof(blk0), true);
    for (int i = 0; i <= HF14A_TCL_MAX_RETRIES; i++) {
        mock_add_raw(&m, STATUS_HF_TAG_NO, NULL, 0, false);
    }

    uint8_t apdu[5] = { 0x90, 0xBD, 0x00, 0x00, 0x00 };
    uint8_t out[32];
    uint16_t out_len = 99;
    uint8_t rc = hf14a_tcl_transceive(&st, mock_xfer, test_crc14a, &m, apdu, sizeof(apdu), out, sizeof(out), &out_len);
    assert(rc == STATUS_HF_TAG_NO);
    assert(out_len == 0u);
}

static void test_pcd_chaining(void) {
    hf14a_tcl_state_t st;
    uint8_t ats[2] = { 0x05, 0x00 }; /* FSC=16 -> max_tx_inf=13 */
    hf14a_tcl_init(&st, ats, 2, 64u);

    mock_link_t m;
    memset(&m, 0, sizeof(m));
    uint8_t rack0[1] = { 0xA2 };
    uint8_t final_resp[3] = { 0x03, 0x91, 0x00 };
    mock_add_raw(&m, STATUS_HF_TAG_OK, rack0, sizeof(rack0), true);
    mock_add_raw(&m, STATUS_HF_TAG_OK, final_resp, sizeof(final_resp), true);

    uint8_t apdu[20];
    for (int i = 0; i < 20; i++) apdu[i] = (uint8_t)i;
    uint8_t out[32];
    uint16_t out_len = 0;
    uint8_t rc = hf14a_tcl_transceive(&st, mock_xfer, test_crc14a, &m, apdu, sizeof(apdu), out, sizeof(out), &out_len);
    assert(rc == STATUS_HF_TAG_OK);
    assert(out_len == 2u);
    assert(out[0] == 0x91 && out[1] == 0x00);
    assert(st.block_num == 0u);
}

int main(void) {
    test_fsc_parsing();
    test_picc_chaining_and_wtx();
    test_broken_chain_returns_error();
    test_pcd_chaining();
    printf("test_hf14a_tcl: all tests passed\n");
    return 0;
}
