// Real Indala 64-bit PSK1 codec, RF/2 phase at RF/32, without Nordic hardware.
#include <assert.h>
#include <math.h>
#include <stdio.h>
#include <string.h>

#include "protocols/indala.h"

static const uint8_t frame[8] = {0xA0, 0x00, 0x00, 0x00, 0x87, 0xAE, 0x90, 0xE1};
static const uint8_t alt_frame[8] = {0xA0, 0x00, 0x00, 0x00, 0xB3, 0x23, 0xA0, 0x31};
static int16_t samples[32 * 64 * 5];

static void synthesize(const uint8_t *target, bool inverted, int dc, bool changing) {
    for (unsigned i = 0; i < sizeof(samples) / sizeof(samples[0]); i++) {
        unsigned bit = (i / 32) % 64;
        unsigned value = (target[bit / 8] >> (7 - bit % 8)) & 1;
        if (changing && (i / 2048) % 2 && bit == 55) value ^= 1;
        int phase = ((i & 1) ^ value ^ inverted) ? 1 : -1;
        int envelope = dc ? (int)(700 * sin(i * 0.02)) : 0;
        samples[i] = dc + envelope + phase * 120 + (int)(i * 13 % 31) - 15;
    }
}

static bool read_expected(size_t start, size_t end, const uint8_t *expected) {
    void *codec = indala.alloc();
    indala.decoder.start(codec, 0);
    bool ok = false;
    for (size_t i = start; i < end && !ok; i++) {
        if (indala.decoder.feed(codec, (uint16_t)samples[i])) {
            assert(memcmp(indala.get_data(codec), expected, 8) == 0);
            ok = true;
        }
    }
    indala.free(codec);
    return ok;
}

int main(void) {
    for (unsigned inverted = 0; inverted < 2; inverted++) {
        for (unsigned dc = 0; dc < 2; dc++) {
            synthesize(frame, inverted, dc ? 8000 : 0, false);
            for (unsigned start = 0; start < 2048; start += 7)
                assert(read_expected(start, sizeof(samples) / sizeof(samples[0]), frame));
            // A single valid frame must not be accepted without confirmation.
            assert(!read_expected(0, 2048, frame));
        }
    }

    synthesize(alt_frame, false, 8000, false);
    for (unsigned start = 0; start < 32; start++)
        assert(read_expected(start, sizeof(samples) / sizeof(samples[0]), alt_frame));

    synthesize(frame, false, 8000, true);
    assert(!read_expected(0, sizeof(samples) / sizeof(samples[0]), frame));

    for (unsigned i = 0; i < sizeof(samples) / sizeof(samples[0]); i++)
        samples[i] = 8000 + (int)(i * 103 % 1001) - 500;
    assert(!read_expected(0, sizeof(samples) / sizeof(samples[0]), frame));

    uint32_t blks[3] = {0};
    assert(indala_t55xx_writer((uint8_t *)frame, blks) == 3);
    assert(blks[1] == 0xA0000000U && blks[2] == 0x87AE90E1U);

    puts("PASS: Indala 64-bit PSK1, all phases/polarities, signed samples, two-frame confirmation, changing IDs and noise rejected");
    return 0;
}
