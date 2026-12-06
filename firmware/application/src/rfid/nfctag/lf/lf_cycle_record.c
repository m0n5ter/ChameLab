#include "lf_cycle_record.h"

#include <string.h>

static uint32_t read_be32(const uint8_t *p) {
    return ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16) | ((uint32_t)p[2] << 8) | p[3];
}

static void write_be32(uint8_t *p, uint32_t v) {
    p[0] = (uint8_t)(v >> 24);
    p[1] = (uint8_t)(v >> 16);
    p[2] = (uint8_t)(v >> 8);
    p[3] = (uint8_t)v;
}

bool lf_freq_valid(uint32_t freq_hz) {
    return freq_hz == 0 || (freq_hz >= LF_FREQ_MIN_HZ && freq_hz <= LF_FREQ_MAX_HZ);
}

uint32_t lf_freq_normalize(uint32_t freq_hz) {
    return freq_hz == 0 ? LF_FREQ_DEFAULT_HZ : freq_hz;
}

bool lf_cycle_valid(const uint8_t *data, uint16_t length) {
    if (!data || length < LF_CYCLE_SIZE_V5 || data[LF_CYCLE_MARKER] != 0xC7) return false;
    uint8_t version = data[LF_CYCLE_VERSION];
    uint8_t count = data[LF_CYCLE_COUNT];
    if (version == 4 || version == 5) {
        if (count < 2 || count > LF_CYCLE_MAX) return false;
    } else if (version == 6) {
        if (length < LF_CYCLE_SIZE || count < 1 || count > LF_CYCLE_MAX) return false;
        for (uint8_t i = 0; i < count; i++) {
            if (!lf_freq_valid(read_be32(data + LF_CYCLE_FREQS + i * LF_CYCLE_FREQ_SIZE))) return false;
        }
    } else {
        return false;
    }
    for (uint8_t i = 1; i < count; i++) {
        const uint8_t *entry = data + LF_CYCLE_EXTRAS + (i - 1) * LF_CYCLE_ENTRY_SIZE;
        if (lf_tag_id_size((tag_specific_type_t)((entry[0] << 8) | entry[1])) == 0) return false;
    }
    return true;
}

bool lf_cycle_has_list(const uint8_t *data, uint16_t length) {
    return lf_cycle_valid(data, length) && data[LF_CYCLE_COUNT] >= 2;
}

lf_cycle_settings_t lf_cycle_settings(const uint8_t *data, uint16_t length) {
    lf_cycle_settings_t s = {LF_CYCLE_MODE_PER_FIELD, 1, 0};
    if (!lf_cycle_has_list(data, length)) return s;
    if (data[LF_CYCLE_VERSION] == 4) {
        // v4 only cycled while the field was present, bursts and silence in bytes 19/20.
        s.mode = LF_CYCLE_MODE_WHILE_PRESENT;
        s.bursts = data[19];
        s.silence = data[20];
    } else {
        s.mode = data[LF_CYCLE_MODE];
        s.bursts = data[LF_CYCLE_BURSTS];
        s.silence = data[LF_CYCLE_SILENCE];
    }
    if (s.mode > LF_CYCLE_MODE_WHILE_PRESENT) s.mode = LF_CYCLE_MODE_PER_FIELD;
    if (s.bursts < 1 || s.bursts > LF_CYCLE_BURSTS_MAX) s.bursts = 1;
    if (s.silence > LF_CYCLE_SILENCE_MAX) s.silence = 0;
    return s;
}

bool lf_cycle_settings_valid(lf_cycle_settings_t settings) {
    return settings.mode <= LF_CYCLE_MODE_WHILE_PRESENT && settings.bursts >= 1 &&
           settings.bursts <= LF_CYCLE_BURSTS_MAX && settings.silence <= LF_CYCLE_SILENCE_MAX;
}

void lf_cycle_store_settings(uint8_t *data, lf_cycle_settings_t settings) {
    data[LF_CYCLE_MODE] = settings.mode;
    data[LF_CYCLE_BURSTS] = settings.bursts;
    data[LF_CYCLE_SILENCE] = settings.silence;
}

uint32_t lf_cycle_freq(const uint8_t *data, uint16_t length, uint8_t index) {
    if (!lf_cycle_valid(data, length) || data[LF_CYCLE_VERSION] < 6 || index >= data[LF_CYCLE_COUNT]) {
        return LF_FREQ_DEFAULT_HZ;
    }
    return lf_freq_normalize(read_be32(data + LF_CYCLE_FREQS + index * LF_CYCLE_FREQ_SIZE));
}

void lf_cycle_store_freq(uint8_t *data, uint8_t index, uint32_t freq_hz) {
    if (!data || index >= LF_CYCLE_MAX) return;
    uint32_t stored = (freq_hz == 0 || freq_hz == LF_FREQ_DEFAULT_HZ) ? 0 : freq_hz;
    write_be32(data + LF_CYCLE_FREQS + index * LF_CYCLE_FREQ_SIZE, stored);
}

bool lf_cycle_has_custom_freqs(const uint8_t *data, uint16_t length) {
    if (!lf_cycle_valid(data, length) || data[LF_CYCLE_VERSION] < 6) return false;
    for (uint8_t i = 0; i < data[LF_CYCLE_COUNT]; i++) {
        if (lf_cycle_freq(data, length, i) != LF_FREQ_DEFAULT_HZ) return true;
    }
    return false;
}

bool lf_cycle_prepare_save(uint8_t *data, uint16_t length) {
    if (!lf_cycle_valid(data, length)) return false;
    if (data[LF_CYCLE_VERSION] == 4) {
        // Keep every card, its order and the while-present timing; only the layout
        // of the settings bytes changes. Doing this at save time lets the existing
        // CRC check detect the migration and persist the complete v5 record.
        lf_cycle_settings_t s = lf_cycle_settings(data, length);
        data[LF_CYCLE_VERSION] = 5;
        memset(data + LF_CYCLE_COUNT + 1, 0, LF_CYCLE_EXTRAS - LF_CYCLE_COUNT - 1);
        lf_cycle_store_settings(data, s);
    }
    return true;
}
