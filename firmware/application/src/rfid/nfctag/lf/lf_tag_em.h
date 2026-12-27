#pragma once

#include <stdbool.h>

#include "lf_cycle_record.h"
#include "rfid_main.h"
#include "tag_emulation.h"

#define LF_EM410X_TAG_ID_SIZE 5
#define LF_EM410X_ELECTRA_TAG_ID_SIZE 13
#define LF_IOPROX_TAG_ID_SIZE 16
#define LF_HIDPROX_TAG_ID_SIZE 13
#define LF_VIKING_TAG_ID_SIZE 4
#define LF_PAC_TAG_ID_SIZE 8
#define LF_JABLOTRON_TAG_ID_SIZE 5
#define LF_IDTECK_TAG_ID_SIZE 8
#define LF_INDALA_TAG_ID_SIZE 8
#define LF_PYRAMID_TAG_ID_SIZE 16
#define LF_PARADOX_TAG_ID_SIZE 12
// Card cycle record. The slot's own card stays first for the legacy commands
// (zero-padded to 16 bytes), then marker, version, total card count, five
// reserved bytes (word alignment; once held bursts and silence) and up to seven
// extra cards. Each extra card is its tag type (u16, big-endian) and 16 data
// bytes, so cards of any LF type can be mixed in one cycle. On each field
// appearance the firmware emulates the next card in the list (see lf_tag_em.c);
// there is no per-card timing. The size stays word-aligned and unchanged from
// the previous format: v4 lists are read in full and upgraded to v5 on save.

void lf_tag_125khz_sense_switch(bool enable);
int lf_tag_data_loadcb(tag_specific_type_t type, tag_data_buffer_t *buffer);
int lf_tag_data_savecb(tag_specific_type_t type, tag_data_buffer_t *buffer);
bool lf_tag_em410x_data_factory(uint8_t slot, tag_specific_type_t tag_type);
bool lf_tag_hidprox_data_factory(uint8_t slot, tag_specific_type_t tag_type);
bool lf_tag_ioprox_data_factory(uint8_t slot, tag_specific_type_t tag_type);
bool lf_tag_viking_data_factory(uint8_t slot, tag_specific_type_t tag_type);
bool lf_tag_pac_data_factory(uint8_t slot, tag_specific_type_t tag_type);
bool lf_tag_jablotron_data_factory(uint8_t slot, tag_specific_type_t tag_type);
bool lf_tag_idteck_data_factory(uint8_t slot, tag_specific_type_t tag_type);
bool lf_tag_indala_data_factory(uint8_t slot, tag_specific_type_t tag_type);
bool lf_tag_pyramid_data_factory(uint8_t slot, tag_specific_type_t tag_type);
bool lf_tag_paradox_data_factory(uint8_t slot, tag_specific_type_t tag_type);
bool is_lf_field_exists(void);
void lf_tag_get_cycle_pos(uint8_t slot, uint8_t count, uint8_t *index_out, bool *emulating_out);
bool lf_tag_load_profile_list(uint8_t slot, uint16_t count, uint16_t start_index, uint8_t mode, uint8_t bursts, uint8_t silence);
void lf_tag_clear_profile_state(void);
bool lf_tag_has_pwm_seq(void);
bool lf_tag_restore_profile_sequence(uint8_t slot);
void lf_tag_profile_process(void);
void lf_tag_get_profile_pos(uint8_t slot, uint16_t count, uint8_t mode, uint16_t selected, uint16_t *index_out, bool *emulating_out);
