#include "hf_compact_record.h"
#include <string.h>

static const uint16_t ntag_pages[] = {56, 146, 242, 16, 48, 33, 54, 31, 52};
static const uint16_t config_pages[] = {41, 131, 227, 0, 0, 16, 37, 16, 37};
static const uint8_t version_sizes[] = {15, 17, 19, 0, 0, 11, 14, 11, 14};
static const uint8_t trailer[16] = {
    255, 255, 255, 255, 255, 255, 255, 7, 128, 105, 255, 255, 255, 255, 255, 255
};

static bool classic(uint16_t type) { return type >= 1000 && type <= 1003; }
static bool ntag(uint16_t type) { return type >= 1100 && type <= 1108; }

uint16_t hf_compact_memory_size(uint16_t type) {
    static const uint16_t classic_bytes[] = {320, 1024, 2048, 4096};
    if (classic(type)) return classic_bytes[type - 1000];
    if (ntag(type)) return ntag_pages[type - 1100] * 4;
    return 0;
}

bool hf_compact_defaults(uint16_t type, uint8_t *memory, size_t capacity) {
    size_t length = hf_compact_memory_size(type);
    if (!length || capacity < length) return false;
    memset(memory, 0, length);
    if (classic(type)) {
        for (size_t block = 0; block < length / 16; block++) {
            if ((block < 128 && block % 4 == 3) || (block >= 128 && block % 16 == 15)) {
                memcpy(memory + block * 16, trailer, sizeof(trailer));
            }
        }
        return true;
    }

    unsigned index = type - 1100;
    const uint8_t first_pages[] = {4, 104, 149, 113, 250, 92, 100, 128, 66, 72, 15, 224};
    memcpy(memory, first_pages, sizeof(first_pages));
    if (type >= 1103 && type <= 1106) memory[10] = memory[11] = 0;
    unsigned cfg = config_pages[index];
    if (cfg) {
        memory[cfg * 4 + 3] = 255;
        memset(memory + (cfg + 2) * 4, 255, 4);
        if (type == 1105 || type == 1106) memory[(cfg + 1) * 4 + 1] = 5;
        if (type <= 1102) memory[cfg * 4] = 4;
    }
    if (type == 1104) {
        const uint8_t ulc_key[] = {73, 69, 77, 75, 65, 69, 82, 66, 33, 78, 65, 67, 85, 79, 89, 70};
        memory[42 * 4] = 48;
        memcpy(memory + 44 * 4, ulc_key, sizeof(ulc_key));
    }
    if (version_sizes[index]) {
        // Version occupies two pages immediately before the eight signature pages.
        uint8_t *version = memory + length - 40;
        version[1] = 4;
        version[2] = type == 1105 || type == 1106 ? 3 : 4;
        version[3] = type >= 1107 ? 1 : 2;
        version[4] = 1;
        version[6] = version_sizes[index];
        version[7] = 3;
    }
    return true;
}

static bool uid_valid(uint8_t size) { return size == 4 || size == 7 || size == 10; }

static bool config_valid(const hf_compact_card_t *card) {
    if (classic(card->type)) return card->config[0] <= 4 && !(card->config[1] & 128) &&
        ((card->config[1] >> 5) & 3) <= 2;
    if (ntag(card->type)) return ((card->config[0] >> 1) & 7) <= 4 && card->config[3] == 0;
    return true;
}

// Validates variable-length payloads before either reading or writing them.
static bool payload_valid(uint16_t type, const uint8_t *data, size_t length) {
    uint16_t memory_size = hf_compact_memory_size(type);
    if (memory_size) return length == memory_size;
    if (type == 3000) {
        if (!length || data[0] > 12) return false;
        size_t offset = 1;
        for (unsigned i = 0; i < data[0]; i++) {
            if (offset >= length) return false;
            size_t cmd = data[offset++];
            if (cmd > 16 || cmd > length - offset) return false;
            offset += cmd;
            if (offset >= length) return false;
            size_t response = data[offset++];
            if (response > 253 || response > length - offset) return false;
            offset += response;
        }
        return offset == length;
    }
    if (type == 3001) {
        static const uint8_t limits[] = {255, 32, 2, 16};
        size_t offset = 0;
        for (unsigned i = 0; i < 4; i++) {
            if (offset >= length) return false;
            size_t count = data[offset++];
            if (count > limits[i] || count > length - offset) return false;
            offset += count;
        }
        return length - offset == 50;
    }
    return false;
}

static unsigned sector_count(uint16_t type) {
    static const uint8_t counts[] = {5, 16, 32, 40};
    return counts[type - 1000];
}

static size_t chunk_offset(bool mf1, unsigned index) {
    if (!mf1) return index * 16;
    return index < 32 ? index * 64 : 2048 + (index - 32) * 256;
}

static size_t chunk_length(bool mf1, unsigned index, size_t memory_size) {
    size_t offset = chunk_offset(mf1, index);
    size_t maximum = mf1 ? (index < 32 ? 64 : 256) : 16;
    return memory_size - offset < maximum ? memory_size - offset : maximum;
}

size_t hf_compact_encode(const hf_compact_card_t *card, uint8_t *out, size_t capacity) {
    if (!card || !out || !uid_valid(card->uid_size) ||
            card->payload_size > HF_COMPACT_MAX_PAYLOAD ||
            !payload_valid(card->type, card->payload, card->payload_size) || !config_valid(card)) return 0;
    size_t offset = 10 + card->uid_size + card->ats_size;
    if (capacity < offset) return 0;
    out[0] = 200;
    out[1] = 1;
    out[2] = card->type >> 8;
    out[3] = card->type;
    out[4] = 0;
    out[5] = card->uid_size;
    memcpy(out + 6, card->atqa, 2);
    out[8] = card->sak;
    memcpy(out + 9, card->uid, card->uid_size);
    out[9 + card->uid_size] = card->ats_size;
    memcpy(out + 10 + card->uid_size, card->ats, card->ats_size);

    bool mf1 = classic(card->type);
    if (!mf1 && !ntag(card->type)) {
        if (card->payload_size > capacity - offset) return 0;
        memcpy(out + offset, card->payload, card->payload_size);
        return offset + card->payload_size;
    }
    size_t prefix = mf1 ? 16 : 12;
    if (prefix > capacity - offset) return 0;
    memcpy(out + offset, card->config, 4);
    offset += 4;
    if (mf1) {
        memcpy(out + offset, card->nonce, 4);
        offset += 4;
    }
    size_t bitmap_offset = offset;
    memset(out + offset, 0, 8);
    offset += 8;

    // One small default chunk avoids a second full-card temporary allocation.
    unsigned chunks = mf1 ? sector_count(card->type) : (card->payload_size + 15u) / 16u;
    uint8_t ntag_default[968];
    if (!mf1) hf_compact_defaults(card->type, ntag_default, sizeof(ntag_default));
    for (unsigned index = 0; index < chunks; index++) {
        size_t start = chunk_offset(mf1, index);
        size_t length = chunk_length(mf1, index, card->payload_size);
        uint8_t expected[256] = {0};
        if (mf1) memcpy(expected + length - 16, trailer, 16);
        else memcpy(expected, ntag_default + start, length);
        const uint8_t *actual = card->payload + start;
        if (memcmp(expected, actual, length) == 0) continue;
        if (mf1 && index == 0 && memcmp(expected + 16, actual + 16, length - 16) == 0) {
            out[4] = 1;
            // Block zero follows the bitmap before all sectors.
            if (16 > capacity - offset) return 0;
            memcpy(out + offset, actual, 16);
            offset += 16;
            continue;
        }
        out[bitmap_offset + 7 - index / 8] |= 1u << (index % 8);
        if (length > capacity - offset) return 0;
        memcpy(out + offset, actual, length);
        offset += length;
    }
    return offset;
}

bool hf_compact_decode(const uint8_t *record, size_t length, hf_compact_card_t *card) {
    if (!record || !card || length < 14 || length > HF_COMPACT_MAX_RECORD + 3 ||
            record[0] != 200 || record[1] != 1 || !uid_valid(record[5])) return false;
    memset(card, 0, sizeof(*card));
    card->type = ((uint16_t)record[2] << 8) | record[3];
    card->uid_size = record[5];
    size_t offset = 10 + card->uid_size;
    if (offset > length) return false;
    memcpy(card->atqa, record + 6, 2);
    card->sak = record[8];
    memcpy(card->uid, record + 9, card->uid_size);
    card->ats_size = record[offset - 1];
    if (card->ats_size > length - offset) return false;
    memcpy(card->ats, record + offset, card->ats_size);
    offset += card->ats_size;
    bool mf1 = classic(card->type);
    uint16_t memory_size = hf_compact_memory_size(card->type);
    if (memory_size) {
        size_t prefix = mf1 ? 16 : 12;
        if (prefix > length - offset || record[4] > (mf1 ? 1 : 0)) return false;
        memcpy(card->config, record + offset, 4);
        offset += 4;
        if (mf1) {
            memcpy(card->nonce, record + offset, 4);
            offset += 4;
        }
        const uint8_t *bitmap = record + offset;
        offset += 8;
        unsigned chunks = mf1 ? sector_count(card->type) : (memory_size + 15u) / 16u;
        for (unsigned index = chunks; index < 64; index++) {
            if (bitmap[7 - index / 8] & (1u << (index % 8))) return false;
        }
        hf_compact_defaults(card->type, card->payload, sizeof(card->payload));
        card->payload_size = memory_size;
        if (record[4]) {
            if ((bitmap[7] & 1) || 16 > length - offset) return false;
            memcpy(card->payload, record + offset, 16);
            offset += 16;
        }
        for (unsigned index = 0; index < chunks; index++) {
            if (!(bitmap[7 - index / 8] & (1u << (index % 8)))) continue;
            size_t start = chunk_offset(mf1, index);
            size_t count = chunk_length(mf1, index, memory_size);
            if (count > length - offset) return false;
            memcpy(card->payload + start, record + offset, count);
            offset += count;
        }
    } else {
        if (record[4] || length - offset > sizeof(card->payload) + 3) return false;
        // Locate the exact variable-length payload before the optional FDS padding.
        size_t available = length - offset;
        bool valid = false;
        for (size_t padding = 0; padding <= 3 && padding <= available; padding++) {
            size_t count = available - padding;
            if (count <= sizeof(card->payload) && payload_valid(card->type, record + offset, count)) {
                card->payload_size = count;
                memcpy(card->payload, record + offset, count);
                offset += count;
                valid = true;
                break;
            }
        }
        if (!valid) return false;
    }
    if (length - offset > 3) return false;
    while (offset < length) if (record[offset++] != 0) return false;
    return config_valid(card);
}
