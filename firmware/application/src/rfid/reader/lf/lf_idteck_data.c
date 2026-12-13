#include "lf_psk1_data.h"
#include "lf_reader_data.h"
#include "protocols/idteck.h"

bool idteck_read(uint8_t *data, uint32_t timeout_ms) {
    return lf_psk1_read_protocol(&idteck, data, timeout_ms);
}
