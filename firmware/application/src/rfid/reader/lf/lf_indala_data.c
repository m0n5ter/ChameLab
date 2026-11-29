#include "lf_psk1_data.h"
#include "lf_reader_data.h"
#include "protocols/indala.h"

bool indala_read(uint8_t *data, uint32_t timeout_ms) {
    return lf_psk1_read_protocol(&indala, data, timeout_ms);
}
