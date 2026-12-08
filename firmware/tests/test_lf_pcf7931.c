// Host regression test for PCF7931 support. Simulates the tag's CDP envelope
// at 125 kS/s (1 sample per T0 = 8 us), decodes the firmware's PWM write
// sequences (PMC pulse + gap-coded frame), checks password/BWP/PAC/parity, and
// feeds the read-after-write block back into the real firmware decoder.
#include <assert.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "app_status.h"
#include "bsp_time.h"
#include "bsp_wdt.h"
#include "lf_125khz_radio.h"
#include "lf_pcf7931_data.h"
#include "lf_reader_generic.h"

/* ---------------------------------------------------------------- stubs */

void pac_invalidate_capture(void) {}
static autotimer sim_timer;
static uint32_t sim_time_ms;

void bsp_wdt_feed(void) {
    sim_timer.time++;
}
void bsp_delay_ms(uint16_t ms) { (void)ms; }
void bsp_delay_us(uint32_t us) { (void)us; }

autotimer *bsp_obtain_timer(uint32_t start_value) {
    sim_timer.time = start_value;
    sim_timer.busy = 1;
    return &sim_timer;
}
void bsp_return_timer(autotimer *t) { t->busy = 0; }

/* ---------------------------------------------------------------- model */

#define SAADC_14BIT_SCALE 64 /* >> 6 maps 0..16383 onto 0..255 */

static struct {
    uint8_t mem[8][16];
    uint8_t accepted_gap; /* 4, 5, or 6 T0 accepted by this simulated antenna */
    uint32_t first_rise_t0;
    bool present;
    unsigned writes;
} tag;

static nrf_saadc_value_t sim_samples[262144];
static size_t sim_len;
static size_t sim_pos;

static void emit_cdp_rise(size_t t0) {
    /* Simulate LF_OA rise + exponential decay (matches PCF_RX_SLOPE/FLOOR/REACH). */
    assert(t0 + 48 < sizeof(sim_samples) / sizeof(sim_samples[0]));
    sim_samples[t0]     = (nrf_saadc_value_t)(20 * SAADC_14BIT_SCALE);
    sim_samples[t0 + 1] = (nrf_saadc_value_t)(190 * SAADC_14BIT_SCALE);
    for (size_t k = 2; k < 48; k++) {
        int val = 190 - (int)(k * 6);
        if (val < 15) val = 15;
        if (t0 + k >= sim_len) {
            sim_samples[t0 + k] = (nrf_saadc_value_t)(val * SAADC_14BIT_SCALE);
        }
    }
}

static size_t render_cdp_block(size_t start_t0, const uint8_t blk[16]) {
    /* Fill baseline low floor during block, then add rises at low->high CDP edges. */
    assert(start_t0 + 8192 + 384 < sizeof(sim_samples) / sizeof(sim_samples[0]));
    for (size_t t = start_t0; t < start_t0 + 8192; t++) {
        sim_samples[t] = (nrf_saadc_value_t)(18 * SAADC_14BIT_SCALE);
    }
    /* CDP: transition at every bit boundary (every 64 T0), plus mid-bit (+32) for '0'.
     * Every block starts at lower level, so first boundary (t=0) is a rise. */
    int level = 0;
    for (size_t bit = 0; bit < 128; bit++) {
        size_t t_bnd = start_t0 + bit * 64u;
        level ^= 1;
        if (level == 1) emit_cdp_rise(t_bnd);

        uint8_t b = (blk[bit >> 3] >> (bit & 7)) & 1u;
        if (b == 0) {
            level ^= 1;
            if (level == 1) emit_cdp_rise(t_bnd + 32u);
        }
    }
    /* PMC window (384 T0 unmodulated carrier ~85) */
    for (size_t t = start_t0 + 8192; t < start_t0 + 8192 + 384; t++) {
        sim_samples[t] = (nrf_saadc_value_t)(85 * SAADC_14BIT_SCALE);
    }
    return start_t0 + 8192 + 384;
}

static void prepare_read_stream(void) {
    sim_len = 0;
    sim_pos = 0;
    sim_time_ms = 0;
    sim_timer.time = 0;
    if (!tag.present) {
        for (size_t t = 0; t < 200000; t++) sim_samples[t] = (nrf_saadc_value_t)(85 * SAADC_14BIT_SCALE);
        sim_len = 200000;
        return;
    }
    size_t max_t = 220000;
    for (size_t t = 0; t < max_t; t++) {
        sim_samples[t] = (nrf_saadc_value_t)(85 * SAADC_14BIT_SCALE);
    }

    uint8_t b1 = tag.mem[1][14];
    uint8_t rfb = b1 & 7u;
    bool rb1 = (b1 & 0x80u) != 0;
    uint8_t rlb = tag.mem[1][15] & 7u;
    uint8_t order[9];
    uint8_t period = 0;
    if (rb1) order[period++] = 1;
    for (uint8_t i = 0; i < 8; i++) {
        uint8_t blk = (uint8_t)((rfb + i) & 7u);
        order[period++] = blk;
        if (blk == rlb) break;
    }

    size_t pos = tag.first_rise_t0;
    size_t idx = 0;
    while (pos + 8600 < max_t) {
        uint8_t blk = order[idx % period];
        uint8_t visible[16];
        memcpy(visible, tag.mem[blk], 16);
        /* When PAC=1, block 0 password (bytes 0..6) reads out as zero. */
        if (blk == 0 && (tag.mem[0][7] & 1u)) {
            memset(visible, 0, 7);
        }
        pos = render_cdp_block(pos, visible);
        idx++;
    }
    sim_len = max_t;
}

void start_lf_125khz_radio(void) {
    prepare_read_stream();
}

void stop_lf_125khz_radio(void) {}

void lf_125khz_radio_saadc_continuous_enable(void) {
    sim_pos = 0;
}

size_t lf_125khz_radio_saadc_continuous_read(nrf_saadc_value_t **buf_out) {
    if (sim_pos + 2048 <= sim_len) {
        *buf_out = &sim_samples[sim_pos];
        sim_pos += 2048;
        sim_time_ms += 16;
        sim_timer.time = sim_time_ms;
        return 2048;
    }
    sim_time_ms += 100;
    sim_timer.time = sim_time_ms;
    return 0;
}

void lf_125khz_radio_saadc_continuous_next(void) {}

size_t lf_125khz_radio_saadc_continuous_stop(nrf_saadc_value_t **buf_out) {
    *buf_out = NULL;
    return 0;
}

void lf_125khz_radio_play_sequence(const uint16_t *pre_val, uint32_t pre_repeats,
                                   const uint16_t *seq, uint16_t len) {
    assert(pre_val != NULL && *pre_val == 2);
    uint32_t pulse_t0 = pre_repeats + 1u;

    /* Prepare default baseline stream (no echo unless write succeeds). */
    sim_len = pulse_t0 + len + 16000;
    assert(sim_len < sizeof(sim_samples) / sizeof(sim_samples[0]));
    for (size_t t = 0; t < sim_len; t++) {
        sim_samples[t] = (nrf_saadc_value_t)(85 * SAADC_14BIT_SCALE);
    }
    sim_pos = 0;
    sim_time_ms = 0;
    sim_timer.time = 0;

    if (!tag.present) return;

    /* Render first block RFB up to the PMC pulse so first_rise_b is recorded. */
    uint8_t rfb = tag.mem[1][14] & 7u;
    uint8_t first_blk = (tag.mem[1][14] & 0x80u) ? 1u : rfb;
    uint8_t visible[16];
    memcpy(visible, tag.mem[first_blk], 16);
    if (first_blk == 0 && (tag.mem[0][7] & 1u)) memset(visible, 0, 7);
    render_cdp_block(tag.first_rise_t0, visible);

    /* Check PMC pulse timing (319..351 T0 after block end, length 3 T0). */
    uint32_t blk_end = tag.first_rise_t0 + 8192u;
    if (pulse_t0 < blk_end + 319u || pulse_t0 > blk_end + 351u) return;
    if (len < 32u || seq[0] != 0 || seq[1] != 0 || seq[2] != 0 || seq[3] != 2) return;

    /* Decode bits starting at offset 32 in seq (128 T0 per bit). */
    uint8_t bits[80];
    uint32_t nbits = 0;
    uint32_t off = 32u;
    while (off + 128u <= len && nbits < 80) {
        int gap_at = -1;
        uint32_t gap_len = 0;
        for (uint32_t i = 0; i < 128u; i++) {
            if (seq[off + i] == 0) {
                if (gap_at < 0) gap_at = (int)i;
                gap_len++;
            }
        }
        if (gap_at < 0) break;
        if (gap_len != tag.accepted_gap) return; /* wrong antenna gap width */
        if (gap_at >= 32 && gap_at <= 40) {
            bits[nbits++] = 1;
        } else if (gap_at >= 96 && gap_at <= 104) {
            bits[nbits++] = 0;
        } else {
            return;
        }
        off += 128u;
    }

    if (nbits < 20) return;
    uint32_t p = 0;
    uint8_t use_pwd = bits[p++];
    bool pac = (tag.mem[0][7] & 1u) != 0;
    if (pac && !use_pwd) return;

    if (use_pwd) {
        if (nbits < 1 + 56 + 20) return;
        uint8_t rx_pwd[7] = {0};
        for (int b = 0; b < 7; b++) {
            for (int k = 0; k < 8; k++) rx_pwd[b] |= (uint8_t)(bits[p++] << k);
        }
        if (pac && memcmp(rx_pwd, tag.mem[0], 7) != 0) return;
    }

    uint32_t parity_start = p;
    uint8_t mode = bits[p++];
    if (mode != 0) return;
    uint8_t blk = 0;
    for (int k = 0; k < 6; k++) blk |= (uint8_t)(bits[p++] << k);
    uint8_t byte_addr = 0;
    for (int k = 0; k < 4; k++) byte_addr |= (uint8_t)(bits[p++] << k);
    uint8_t val = 0;
    for (int k = 0; k < 8; k++) val |= (uint8_t)(bits[p++] << k);
    uint8_t rx_par = bits[p++];

    uint8_t par = 0;
    for (uint32_t i = parity_start; i < p - 1; i++) par ^= bits[i];
    if (par != rx_par) return;
    if (blk >= 8 || byte_addr >= 16) return;
    if ((tag.mem[0][8] >> blk) & 1u) return; /* write-protected */

    tag.mem[blk][byte_addr] = val;
    tag.writes++;

    /* Emit read-after-write block ~900 T0 after end of frame. */
    uint32_t tx_end = pulse_t0 + 32u + p * 128u;
    uint8_t rb[16];
    memcpy(rb, tag.mem[blk], 16);
    if (blk == 0 && (tag.mem[0][7] & 1u)) memset(rb, 0, 7);
    render_cdp_block(tx_end + 900u, rb);
}

void lf_125khz_radio_stop_sequence(void) {}

/* ---------------------------------------------------------------- tests */

static void reset_tag(void) {
    memset(&tag, 0, sizeof(tag));
    tag.present = true;
    tag.first_rise_t0 = 2190u;
    tag.accepted_gap = 5u;
    /* Block 0: pwd 11..77, PAC=0, BWP=0x03 (blocks 0 and 1 protected) */
    uint8_t pwd[7] = {0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77};
    memcpy(tag.mem[0], pwd, 7);
    tag.mem[0][7] = 0x00;
    tag.mem[0][8] = 0x03;
    /* Block 1: sync + RFB=2, RB1=1, RLB=5 (transmits blocks 1, 2, 3, 4, 5) */
    uint8_t sync[8] = {0xAA, 0xBB, 0xCC, 0xDD, 0x12, 0x34, 0x56, 0x78};
    memcpy(tag.mem[1], sync, 8);
    tag.mem[1][14] = 0x82; /* RB1=1, RFB=2 */
    tag.mem[1][15] = 0x05; /* RLB=5 */
    for (int b = 2; b < 8; b++) {
        for (int i = 0; i < 16; i++) tag.mem[b][i] = (uint8_t)(b * 16 + i);
    }
}

static void test_read_with_rb1_and_majority_vote(void) {
    reset_tag();
    pcf7931_data_t out;
    assert(scan_pcf7931(&out) == STATUS_LF_TAG_OK);
    assert(out.flags == PCF7931_FLAG_NUMBERED);
    assert(out.period == 5);
    assert(out.block_valid == 0x3E); /* blocks 1, 2, 3, 4, 5 */
    for (int b = 1; b <= 5; b++) {
        assert(memcmp(&out.mem[b * 16], tag.mem[b], 16) == 0);
        assert(out.copies[b] >= 2);
    }
}

static void test_read_with_pac_hides_password(void) {
    reset_tag();
    tag.mem[0][7] = 0x01; /* PAC=1 */
    tag.mem[1][14] = 0x00; /* RB1=0, RFB=0 */
    tag.mem[1][15] = 0x02; /* RLB=2 -> blocks 0, 1, 2 */
    pcf7931_data_t out;
    assert(scan_pcf7931(&out) == STATUS_LF_TAG_OK);
    assert(out.flags == PCF7931_FLAG_NUMBERED);
    assert(out.period == 3);
    assert(out.block_valid == 0x07);
    for (int i = 0; i < 7; i++) assert(out.mem[i] == 0);
    assert(out.mem[7] == 0x01);
    assert(out.mem[8] == 0x03);
}

static void test_write_retries_gap_width_and_verifies_password(void) {
    reset_tag();
    tag.mem[0][7] = 0x01; /* PAC=1 */
    tag.mem[1][14] = 0x00;
    tag.mem[1][15] = 0x02;
    tag.accepted_gap = 6u; /* requires firmware to retry 5 -> 4 -> 6 T0 */

    pcf7931_write_result_t res;
    uint8_t wrong_pwd[7] = {0};
    assert(pcf7931_write_byte(2, 5, 0xDE, wrong_pwd, true, false, &res) == STATUS_LF_TAG_OK);
    assert(!res.verified);
    assert(!res.rb_valid);
    assert(tag.mem[2][5] == (uint8_t)(2 * 16 + 5));

    uint8_t right_pwd[7] = {0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77};
    assert(pcf7931_write_byte(2, 5, 0xDE, right_pwd, true, true, &res) == STATUS_LF_TAG_OK);
    assert(res.verified);
    assert(res.rb_valid);
    assert(res.rb_block[5] == 0xDE);
    assert(tag.mem[2][5] == 0xDE);

    uint8_t raw[128];
    assert(pcf7931_capture_raw(raw, sizeof(raw), 0, PCF7931_RAW_LAST_WRITE) == sizeof(raw));

    /* Protected block 1 should be refused by the tag. */
    assert(pcf7931_write_byte(1, 0, 0x99, right_pwd, true, false, &res) == STATUS_LF_TAG_OK);
    assert(!res.verified);
    assert(tag.mem[1][0] == 0xAA);
}

static void test_no_tag_returns_not_found(void) {
    reset_tag();
    tag.present = false;
    pcf7931_data_t out;
    assert(scan_pcf7931(&out) == STATUS_LF_TAG_NO_FOUND);
    pcf7931_write_result_t res;
    assert(pcf7931_write_byte(2, 0, 0x12, NULL, false, false, &res) == STATUS_LF_TAG_NO_FOUND);
}

int main(void) {
    test_read_with_rb1_and_majority_vote();
    test_read_with_pac_hides_password();
    test_write_retries_gap_width_and_verifies_password();
    test_no_tag_returns_not_found();
    puts("PCF7931 host tests passed.");
    return 0;
}
