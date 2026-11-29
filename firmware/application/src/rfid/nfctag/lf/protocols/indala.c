#include "indala.h"

#include "t55xx.h"
#include "tag_base_type.h"

static void *indala_alloc(void) {
    return lf_psk1_rf32_alloc(INDALA_PREAMBLE);
}

const protocol indala = {
    .tag_type = TAG_TYPE_INDALA,
    .data_size = INDALA_DATA_SIZE,
    .alloc = indala_alloc,
    .free = lf_psk1_rf32_free,
    .get_data = lf_psk1_rf32_get_data,
    .modulator = (modulator)lf_psk1_64_modulator,
    .decoder =
        {
            .start = lf_psk1_rf32_decoder_start,
            .feed = lf_psk1_rf32_decoder_feed,
        },
};

uint8_t indala_t55xx_writer(uint8_t *uid, uint32_t *blks) {
    return lf_psk1_64_t55xx_writer(T5577_INDALA_CONFIG, uid, blks);
}
