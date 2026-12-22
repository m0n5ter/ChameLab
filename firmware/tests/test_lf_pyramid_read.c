// Host regression test: the real Pyramid codec and FSK demodulator, fed with a
// synthetic FSK2a RF/50 signal as the reader's SAADC sees it. The read must not
// depend on where in a bit the reader starts sampling.
#include <assert.h>
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "protocols/pyramid.h"
#include "protocols/paradox.h"

// A real Farpointe tag's frame (FC 82, CN 12725, 26-bit).
static const uint8_t pyramid_frame[16] = {0x00, 0x01, 0x01, 0x4A, 0x3E, 0x01, 0x01, 0x01,
                                  0x01, 0x01, 0x01, 0x6B, 0xE3, 0x8C, 0xD6, 0x4A};

static const uint8_t paradox_frame[12] = {0x0F, 0x55, 0x55, 0x56, 0x95, 0x59, 0x6A, 0x6A, 0x99, 0x99, 0xA5, 0x9A};

static unsigned rng_state = 1;
static double noise(void) {
    // Sum of uniforms: roughly Gaussian, unit variance.
    double s = 0;
    for (int i = 0; i < 12; i++) {
        rng_state = rng_state * 1103515245u + 12345u;
        s += (double)((rng_state >> 8) & 0xFFFF) / 65536.0;
    }
    return s - 6.0;
}

// Sub-carrier as the tag sends it: whole fc/8 (bit 0) or fc/10 (bit 1) cycles
// up to each bit's RF/50 boundary, one ADC sample per carrier cycle.
static size_t synthesize(uint16_t *out, size_t capacity, unsigned frames, double amplitude, double sigma, const uint8_t *frame, unsigned bit_count) {
    size_t n = 0;
    unsigned emitted = 0;
    for (unsigned f = 0; f < frames; f++) {
        for (unsigned bi = 0; bi < bit_count; bi++) {
            unsigned bit = (frame[bi / 8] >> (7 - bi % 8)) & 1;
            unsigned top = bit ? 10 : 8;
            unsigned boundary = (f * bit_count + bi + 1) * 50;
            while (emitted < boundary) {
                for (unsigned t = 0; t < top && n < capacity; t++) {
                    double level = t < top / 2 ? amplitude : -amplitude;
                    double v = 8000.0 + level + sigma * noise();
                    out[n++] = (uint16_t)(v < 0 ? 0 : v > 16383 ? 16383 : v);
                }
                emitted += top;
            }
        }
    }
    return n;
}

static uint16_t signal[50 * 128 * 4];

static bool read_from(size_t start, size_t count, const protocol *proto, const uint8_t *frame) {
    void *codec = proto->alloc();
    proto->decoder.start(codec, 0);
    bool ok = false;
    for (size_t i = start; i < count && !ok; i++) {
        if (proto->decoder.feed(codec, signal[i])) {
            ok = memcmp(proto->get_data(codec), frame, proto->data_size) == 0;
            assert(ok);  // parity and CRC must never let a wrong frame through
        }
    }
    proto->free(codec);
    return ok;
}

static void test_frame(const protocol *proto, const uint8_t *frame) {
    const unsigned bit_count = (unsigned)proto->data_size * 8;
    // Three frames: a reader starting anywhere in the first one has two more.
    size_t count = synthesize(signal, sizeof(signal) / sizeof(signal[0]), 3, 600, 0, frame, bit_count);
    unsigned failed = 0;
    for (size_t start = 0; start < 50 * bit_count; start += 7) {
        if (!read_from(start, count, proto, frame)) {
            failed++;
            if (failed <= 10) fprintf(stderr, "clean signal: no read starting at sample %zu (bit phase %zu)\n", start, start % 50);
        }
    }
    unsigned noisy_failed = 0, noisy_total = 0;
    for (unsigned trial = 0; trial < 200; trial++) {
        rng_state = trial + 1;
        count = synthesize(signal, sizeof(signal) / sizeof(signal[0]), 3, 300, 300, frame, bit_count);
        size_t start = (trial * 6421u) % (50 * bit_count);
        noisy_total++;
        if (!read_from(start, count, proto, frame)) noisy_failed++;
    }
    printf("FSK type %u: clean %u of %u starts failed; noisy (SNR 0 dB) %u of %u failed\n",
           (unsigned)proto->tag_type, failed, (50 * bit_count + 6) / 7, noisy_failed, noisy_total);
    assert(failed == 0);
    assert(noisy_failed * 20 <= noisy_total);  // at least 95%
    // No tag: noise only must not decode.
    for (size_t i = 0; i < count; i++) signal[i] = (uint16_t)(8000 + 300 * noise());
    assert(!read_from(0, count, proto, frame));
    puts("PASS: FSK read at every bit phase, clean and noisy; noise alone does not decode");
}

int main(void) {
    test_frame(&pyramid, pyramid_frame);
    test_frame(&paradox, paradox_frame);
}
