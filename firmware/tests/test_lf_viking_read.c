// Viking RF/32 Manchester: packed comparator captures, a gap between frames,
// arbitrary half-bit alignment, both polarities and checksum rejection.
#include <assert.h>
#include <stdio.h>
#include <string.h>

#include "protocols/viking.h"

#define CAPTURE_BYTES 768
#define FRAME_SAMPLES (64 * 32)
#define GAP_SAMPLES (8 * 32)

static const uint8_t expected[] = {0xDE, 0xAD, 0xBE, 0xEF};

static void synthesize(uint8_t *samples, unsigned offset, bool inverted, bool corrupt) {
    const uint64_t frame = 0xF20000DEADBEEF78ULL ^ (corrupt ? 1ULL : 0ULL);
    memset(samples, 0, CAPTURE_BYTES);
    for (unsigned i = 0; i < CAPTURE_BYTES * 8; i++) {
        unsigned position = (i + offset) % (FRAME_SAMPLES + GAP_SAMPLES);
        bool level = false;
        if (position < FRAME_SAMPLES) {
            bool bit = (frame >> (63 - position / 32)) & 1u;
            level = (position % 32 < 16) ? bit : !bit;
        }
        // A one-sample glitch must not invalidate a half-bit decision.
        if (i % 107 == 0) level = !level;
        if (level != inverted) samples[i / 8] |= 1u << (7 - i % 8);
    }
}

int main(int argc, char **argv) {
    uint8_t samples[CAPTURE_BYTES], actual[4];
    for (unsigned inv = 0; inv < 2; inv++) {
        for (unsigned offset = 0; offset < FRAME_SAMPLES + GAP_SAMPLES; offset += 17) {
            synthesize(samples, offset, inv, false);
            assert(viking_decode_samples(samples, sizeof(samples), actual));
            assert(memcmp(actual, expected, sizeof(expected)) == 0);
        }
        synthesize(samples, 0, inv, true);
        assert(!viking_decode_samples(samples, sizeof(samples), actual));
    }
    memset(samples, 0, sizeof(samples));
    assert(!viking_decode_samples(samples, sizeof(samples), actual));

    assert(argc == 2);
    FILE *input = fopen(argv[1], "rb");
    uint8_t capture[2048];
    assert(input && fread(capture, 1, sizeof(capture), input) == sizeof(capture));
    fclose(input);
    // Test several windows of the real Proxmark waveform that previously
    // failed the edge reader, including each bit phase and shifted captures.
    for (unsigned offset = 0; offset + CAPTURE_BYTES <= sizeof(capture); offset += 17) {
        assert(viking_decode_samples(capture + offset, CAPTURE_BYTES, actual));
        assert(memcmp(actual, expected, sizeof(expected)) == 0);
    }
    puts("PASS: Viking Manchester polarity, inter-frame gaps, CRC, noise and Proxmark capture");
}
