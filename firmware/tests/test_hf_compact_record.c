#include "hf_compact_record.h"
#include <assert.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static hf_compact_card_t card, decoded;
static uint8_t encoded[HF_COMPACT_MAX_RECORD + 4], expected[HF_COMPACT_MAX_RECORD];

static void check_roundtrip(void) {
    size_t size = hf_compact_encode(&card, encoded, sizeof(encoded));
    assert(size);
    assert(hf_compact_decode(encoded, size, &decoded));
    assert(decoded.type == card.type);
    assert(decoded.uid_size == card.uid_size);
    assert(memcmp(decoded.uid, card.uid, card.uid_size) == 0);
    assert(memcmp(decoded.atqa, card.atqa, 2) == 0);
    assert(decoded.sak == card.sak);
    assert(decoded.ats_size == card.ats_size);
    assert(memcmp(decoded.ats, card.ats, card.ats_size) == 0);
    assert(decoded.payload_size == card.payload_size);
    assert(memcmp(decoded.payload, card.payload, card.payload_size) == 0);
    if (card.type < 3000) assert(memcmp(decoded.config, card.config, 4) == 0);
    if (card.type < 1100) assert(memcmp(decoded.nonce, card.nonce, 4) == 0);
    for (size_t n = 0; n < size; n++) assert(!hf_compact_decode(encoded, n, &decoded));
    for (size_t padding = 0; padding <= 3; padding++) {
        memset(encoded + size, 0, 4);
        assert(hf_compact_decode(encoded, size + padding, &decoded));
    }
    encoded[size] = 1;
    assert(!hf_compact_decode(encoded, size + 1, &decoded));
    encoded[4] = 128;
    assert(!hf_compact_decode(encoded, size, &decoded));
}

int main(int argc, char **argv) {
    assert(argc == 2);
    FILE *file = fopen(argv[1], "r");
    assert(file);
    unsigned type;
    char hex[HF_COMPACT_MAX_RECORD * 2 + 1];
    unsigned vectors = 0;
    while (fscanf(file, "%u %8832s", &type, hex) == 2) {
        memset(&card, 0, sizeof(card));
        card.type = type;
        card.uid_size = 4;
        memcpy(card.uid, "\xDE\xAD\xBE\xEF", 4);
        card.atqa[0] = 4;
        card.sak = 8;
        card.payload_size = hf_compact_memory_size(type);
        if (card.payload_size) {
            assert(hf_compact_defaults(type, card.payload, sizeof(card.payload)));
        } else card.payload_size = type == 3000 ? 1 : 54;
        if (type < 1100) {
            card.config[1] = 32;
            memcpy(card.nonce, "\x01\x02\x03\x04", 4);
        }
        size_t expected_size = strlen(hex) / 2;
        for (size_t i = 0; i < expected_size; i++) {
            char pair[] = {hex[i * 2], hex[i * 2 + 1], 0};
            expected[i] = strtoul(pair, NULL, 16);
        }
        size_t actual_size = hf_compact_encode(&card, encoded, sizeof(encoded));
        assert(actual_size == expected_size);
        assert(memcmp(expected, encoded, actual_size) == 0);
        check_roundtrip();
        if (card.payload_size && type < 3000) {
            // Every block/page boundary, including 4K sectors and NTAG's short final chunk.
            for (unsigned i = 0; i < card.payload_size; i += 16) card.payload[i] ^= 165;
            check_roundtrip();
            memset(card.payload, 127, card.payload_size);
            card.ats_size = 255;
            memset(card.ats, 60, sizeof(card.ats));
            check_roundtrip();
        }
        vectors++;
    }
    assert(vectors == 15);
    fclose(file);
    puts("HF compact record vectors and round-trips passed");
    return 0;
}
