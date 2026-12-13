#include "idteck.h"

#include "t55xx.h"
#include "tag_base_type.h"

static void *idteck_alloc(void) {
    return lf_psk1_rf32_alloc(IDTECK_PREAMBLE);
}

const protocol idteck = {
    .tag_type = TAG_TYPE_IDTECK,
    .data_size = IDTECK_DATA_SIZE,
    .alloc = idteck_alloc,
    .free = lf_psk1_rf32_free,
    .get_data = lf_psk1_rf32_get_data,
    .modulator = (modulator)lf_psk1_64_modulator,
    .decoder =
        {
            .start = lf_psk1_rf32_decoder_start,
            .feed = lf_psk1_rf32_decoder_feed,
        },
};

uint8_t idteck_t55xx_writer(uint8_t *uid, uint32_t *blks) {
    return lf_psk1_64_t55xx_writer(T5577_IDTECK_CONFIG, uid, blks);
}
