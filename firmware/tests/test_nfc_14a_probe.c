#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "nfc_14a.h"
#include "byte_mirror.h"
#include "crc_utils.h"

// The NFCT reports a received frame's length, parity bits included, as bytes << 3 | bits
#define NFCT_RXD_AMOUNT_RXDATABITS_Msk 0x7u
#define NFCT_RXD_AMOUNT_RXDATABYTES_Msk 0xFF8u
static struct { struct { uint32_t AMOUNT; } RXD; } nfct;
#define NRF_NFCT (&nfct)
#define NRF_LOG_INFO(...) ((void)0)

// Globals of nfc_14a.c that the extracted functions use: keep in step with it
nfc_tag_14a_state_t m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
static bool m_first_after_select = false;
static bool m_skip_bare_select = false;
static nfc_tag_14a_sniff_cb_t m_sniff_cb = NULL;
static bool m_sniff_passive = false;
static uint8_t m_uid_incomplete_sak[] = { 0x04, 0xda, 0x17 };
const uint16_t ats_fsdi_table[16] = { 0 };
static void timed_sniff_frame(const uint8_t *data, uint16_t bits, bool is_tx) {
    (void)data;
    (void)bits;
    (void)is_tx;
}

// The tag's reply to the last frame: its bytes, 0 for a 4-bit answer, -1 for silence
static uint8_t reply[16];
static int reply_len;
void nfc_tag_14a_tx_bytes(uint8_t *data, uint32_t bytes, bool appendCrc) {
    (void)appendCrc;
    memcpy(reply, data, bytes);
    reply_len = (int)bytes;
}
void nfc_tag_14a_tx_nbit(uint8_t data, uint32_t bits) {
    (void)bits;
    reply[0] = data;
    reply_len = 0;
}

// Anticollision data of a MIFARE Classic 1K (UID 01020304, ATQA 0004, SAK 08); the tag handler only counts frames
static nfc_tag_14a_uid_size uid_size = NFC_TAG_14A_UID_SINGLE_SIZE;
static uint8_t atqa[2] = { 0x04, 0x00 };
static uint8_t sak[1] = { 0x08 };
static uint8_t uid[10] = { 0x01, 0x02, 0x03, 0x04 };
static nfc_14a_ats_t ats;
static nfc_tag_14a_coll_res_reference_t coll_res = { &uid_size, atqa, sak, uid, &ats };
static unsigned forwarded;
static void on_reset(void) {}
static void on_state(uint8_t *data, uint16_t bits) {
    (void)data;
    (void)bits;
    forwarded++;
}
static nfc_tag_14a_coll_res_reference_t *get_coll_res(void) {
    return &coll_res;
}
nfc_tag_14a_handler_t m_tag_handler = { on_reset, on_state, get_coll_res };

#include "nfc_14a_under_test.c"

static const uint8_t REQA = NFC_TAG_14A_CMD_REQA, WUPA = NFC_TAG_14A_CMD_WUPA, HALT = NFC_TAG_14A_CMD_HALT;
static const uint8_t GEN1A_UNLOCK = 0x40;
static const uint8_t ANTICOLL_CL1[] = { NFC_TAG_14A_CMD_ANTICOLL_OR_SELECT_1, 0x20 };
static const uint8_t SELECT_CL1[] = { NFC_TAG_14A_CMD_ANTICOLL_OR_SELECT_1, 0x70, 0x01, 0x02, 0x03, 0x04, 0x04, 0x8E, 0x25 };
static const uint8_t AUTH_A_56[] = { 0x60, 0x38, 0x3E, 0xC6 };

// Sends a reader frame as the NFCT receives it, odd parity after each byte, and returns the reply length
static int send(const uint8_t *data, size_t bits) {
    static uint8_t frame[MAX_NFC_RX_BUFFER_SIZE];
    uint8_t parity[16];
    for (size_t i = 0; i < (bits + 7) / 8; i++) parity[i] = !__builtin_parity(data[i]);
    nfct.RXD.AMOUNT = nfc_tag_14a_wrap_frame(data, bits, parity, frame);
    reply_len = -1;
    nfc_tag_14a_data_process(frame);
    return reply_len;
}
static int send_short(uint8_t cmd) {
    return send(&cmd, 7);
}
#define send_frame(frame) send(frame, sizeof(frame) * 8)
static void expect_atqa(int len) {
    assert(len == 2 && memcmp(reply, atqa, 2) == 0);
}
static void expect_sak(int len) {
    assert(len == 1 && reply[0] == sak[0]);
}
static void expect_silent(int len) {
    assert(len == -1);
}

static void poll_with_anticollision(void) {
    expect_atqa(send_short(REQA));
    assert(send_frame(ANTICOLL_CL1) == 5 && memcmp(reply, SELECT_CL1 + 2, 5) == 0);
    expect_sak(send_frame(SELECT_CL1));
    assert(m_tag_state_14a == NFC_TAG_STATE_14A_ACTIVE);
}

// Like FIELD_LOST and the NFCT recovery paths, resets only the state, not m_first_after_select
static void field_on_and_select(void) {
    m_tag_state_14a = NFC_TAG_STATE_14A_IDLE;
    poll_with_anticollision();
}

// From a probe: ATQA to the REQA, silence at the SELECT with no anticollision (where the reader pauses), then a normal
// poll, and the AUTH reaches the tag handler
static void expect_probe_passed(void) {
    expect_atqa(send_short(REQA));
    expect_silent(send_frame(SELECT_CL1));
    expect_atqa(send_short(REQA));
    expect_sak(send_frame(SELECT_CL1));
    forwarded = 0;
    expect_silent(send_frame(AUTH_A_56));
    assert(forwarded == 1);
}

// IronLogic with ZERO off: REQA as the first frame after the SAK, REQA -> ATQA, pause (with OTP 1 on), SELECT
static void test_reqa_probe(void) {
    field_on_and_select();
    expect_silent(send_short(REQA));
    assert(m_tag_state_14a == NFC_TAG_STATE_14A_REQA_PROBE);
    expect_probe_passed();
}

// A reader that sends REQA to the selected tag and then runs the anticollision, like an MFRC522 loop without HLTA,
// is answered as by a genuine card
static void test_reqa_probe_answers_anticollision(void) {
    field_on_and_select();
    expect_silent(send_short(REQA));
    poll_with_anticollision();
}

// IronLogic with ZERO on: 50(7) 40(7), REQA -> ATQA, pause (with OTP 1 on), SELECT
static void test_halt_probe(void) {
    field_on_and_select();
    expect_silent(send_short(HALT));
    expect_silent(send_short(GEN1A_UNLOCK));
    expect_probe_passed();
}

// m_first_after_select outlives a field reset right after the SAK, but the next field's first REQA still gets ATQA
static void test_field_reset_after_select(void) {
    field_on_and_select();
    field_on_and_select();
}

// A REQA after another frame (here an AUTH) drops the tag to idle, and the next REQA starts a normal select
static void test_reqa_after_a_command_drops_to_idle(void) {
    field_on_and_select();
    expect_silent(send_frame(AUTH_A_56));
    expect_silent(send_short(REQA));
    assert(m_tag_state_14a == NFC_TAG_STATE_14A_IDLE);
    expect_atqa(send_short(REQA));
    expect_sak(send_frame(SELECT_CL1));
}

// Only a REQA starts the probe: a WUPA right after the SAK drops the tag to idle, like any WUPA to an active tag
static void test_wupa_right_after_select_drops_to_idle(void) {
    field_on_and_select();
    expect_silent(send_short(WUPA));
    assert(m_tag_state_14a == NFC_TAG_STATE_14A_IDLE);
    expect_atqa(send_short(WUPA));
    expect_sak(send_frame(SELECT_CL1));
}

int main(void) {
    test_reqa_probe();
    test_reqa_probe_answers_anticollision();
    test_halt_probe();
    test_field_reset_after_select();
    test_reqa_after_a_command_drops_to_idle();
    test_wupa_right_after_select_drops_to_idle();
    puts("nfc_14a probe tests passed");
    return 0;
}
