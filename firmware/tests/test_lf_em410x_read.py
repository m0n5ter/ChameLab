"""Run the actual firmware LF readers/codecs on a host compiler, without Nordic hardware.

Usage: python3 firmware/tests/test_lf_em410x_read.py (requires gcc).
"""
from pathlib import Path
import subprocess
import tempfile
import sys


def main():
    firmware = Path(__file__).resolve().parents[1]
    src = firmware / "application/src"
    stubs = {
        "nrf_pwm.h": """
#pragma once
#include <stdint.h>
typedef struct { uint16_t channel_0, channel_1, channel_2, counter_top; } nrf_pwm_values_wave_form_t;
typedef struct { union { const nrf_pwm_values_wave_form_t *p_wave_form; } values; uint16_t length; uint32_t repeats, end_delay; } nrf_pwm_sequence_t;
#define NRF_PWM_VALUES_LENGTH(a) (sizeof(a) / (sizeof(uint16_t)))
""",
        "nordic_common.h": "#pragma once\n#define ARRAY_SIZE(a) (sizeof(a) / sizeof((a)[0]))\n#define IS_SET(x, b) (((x) >> (b)) & 1)\n#define SET_BIT(x, b) ((x) |= (1ULL << (b)))\n",
        "nrf_log.h": "#pragma once\n#define NRF_LOG_MODULE_REGISTER()\n#define NRF_LOG_INFO(...) ((void)0)\n#define NRF_LOG_DEBUG(...) ((void)0)\n",
        "nrf_log_ctrl.h": "#pragma once\n",
        "nrf_log_default_backends.h": "#pragma once\n",
        "timeslot.h": "#pragma once\n#include <stdint.h>\ntypedef void (*timeslot_callback_t)();\nvoid request_timeslot(uint32_t time_us, timeslot_callback_t callback);\n",
        "bsp_delay.h": "#pragma once\n#include <stdint.h>\nvoid bsp_delay_ms(uint16_t);\nvoid bsp_delay_us(uint32_t);\n",
        "nrf_gpio.h": "#pragma once\n",
        "nrfx_saadc.h": "#pragma once\n#include <stdint.h>\ntypedef int16_t nrf_saadc_value_t;\n",
        "rfid_main.h": "#pragma once\n",
        "lf_reader_main.h": "#pragma once\n",
        "lf_125khz_radio.h": """
#pragma once
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include "nrfx_saadc.h"
typedef void (*lf_adc_callback_t)(nrf_saadc_value_t *, size_t);
void lf_125khz_radio_saadc_enable(lf_adc_callback_t);
void lf_125khz_radio_saadc_capture_enable(lf_adc_callback_t, nrf_saadc_value_t *, uint16_t);
void lf_125khz_radio_saadc_continuous_enable(void);
size_t lf_125khz_radio_saadc_continuous_read(nrf_saadc_value_t **);
void lf_125khz_radio_saadc_continuous_next(void);
size_t lf_125khz_radio_saadc_continuous_stop(nrf_saadc_value_t **);
void lf_125khz_radio_saadc_disable(void);
void start_lf_125khz_radio(void);
void stop_lf_125khz_radio(void);
void lf_125khz_radio_gpiote_enable(void);
void lf_125khz_radio_gpiote_capture_enable(void);
void lf_125khz_radio_edge_start(void);
uint32_t lf_125khz_radio_edge_interval(void);
bool lf_125khz_radio_capture_bits(uint8_t *, size_t, uint32_t);
void lf_125khz_radio_gpiote_disable(void);
void lf_125khz_radio_play_sequence(const uint16_t *, uint32_t, const uint16_t *, uint16_t);
void lf_125khz_radio_stop_sequence(void);
""",
    }
    with tempfile.TemporaryDirectory(prefix="chamelab-em410x-") as temp:
        temp = Path(temp)
        for name, contents in stubs.items():
            (temp / name).write_text(contents)
        # Copy the reader verbatim so its quoted RF-header include resolves to
        # the host stub instead of the Nordic header beside the original file.
        reader = temp / "lf_em410x_data.c"
        reader.write_bytes((src / "rfid/reader/lf/lf_em410x_data.c").read_bytes())
        binary = temp / "test-em410x"
        includes = [temp, src / "bsp", src / "rfid", src / "rfid/nfctag",
                    src / "rfid/nfctag/lf", src / "rfid/nfctag/lf/utils", src / "rfid/reader/lf", src / "utils"]
        if "--em4x05-only" not in sys.argv:
            sources = [firmware / "tests/test_lf_em410x_read.c", reader,
                       src / "rfid/nfctag/lf/protocols/em410x.c", src / "rfid/nfctag/lf/utils/manchester.c",
                       src / "rfid/parity.c"]
            jablotron = temp / "lf_jablotron_data.c"
            jablotron.write_bytes((src / "rfid/reader/lf/lf_jablotron_data.c").read_bytes())
            sources.extend([jablotron, src / "rfid/nfctag/lf/protocols/jablotron.c", src / "rfid/nfctag/lf/utils/diphase.c"])
            subprocess.run(["gcc", "-std=gnu11", "-Wall", "-Wextra", "-Werror", "-Wno-unused-parameter",
                            "-O2", *[f"-I{p}" for p in includes], *map(str, sources), "-o", str(binary)], check=True)
            subprocess.run([str(binary), *sys.argv[1:]], check=True)
            if len(sys.argv) > 1:
                return
            writer = temp / "lf_t55xx_data.c"
            writer.write_bytes((src / "rfid/reader/lf/lf_t55xx_data.c").read_bytes())
            subprocess.run(["gcc", "-std=gnu11", "-Wall", "-Wextra", "-Werror", "-O2",
                            "-DPROJECT_CHAMELEON_ULTRA", *[f"-I{p}" for p in includes],
                            str(firmware / "tests/test_lf_t55xx_write.c"), str(writer), "-o", str(binary)], check=True)
            subprocess.run([str(binary)], check=True)

            adc_readers = []
            for name in ("lf_pyramid_data.c", "lf_hidprox_data.c", "lf_ioprox_data.c", "lf_reader_generic.c", "lf_psk1_data.c", "lf_idteck_data.c", "lf_indala_data.c", "lf_pac_data.c"):
                (temp / name).write_bytes((src / "rfid/reader/lf" / name).read_bytes())
                adc_readers.append(str(temp / name))
            subprocess.run(["gcc", "-std=gnu11", "-Wall", "-Wextra", "-Werror", "-Wno-unused-parameter",
                            "-Wno-sign-compare", "-O2", *[f"-I{p}" for p in includes], "-I", str(src),
                            str(firmware / "tests/test_lf_adc_read.c"), *adc_readers,
                            *[str(src / "rfid/nfctag/lf/protocols" / name)
                              for name in ("pyramid.c", "paradox.c", "fsk_frame.c", "hidprox.c", "wiegand.c", "ioprox.c", "idteck.c", "indala.c", "pac.c")],
                            str(src / "rfid/nfctag/lf/utils/fskdemod.c"), str(src / "rfid/parity.c"),
                            str(src / "rfid/nfctag/lf/utils/psk1.c"),
                            str(src / "rfid/hex_utils.c"), "-lm", "-o", str(binary)], check=True)
            subprocess.run([str(binary), *[str(firmware / "tests/fixtures" / name) for name in (
                "pac-ble-failed-a1-pcm16.bin", "pac-ble-failed-a2-pcm16.bin", "pac-ble-failed-b-pcm16.bin",
                "pac-ble-failed-c-pcm16.bin", "pac-ble-failed-a3-pcm16.bin",
                "pac-proxmark3-card0001-pcm16.bin")]], check=True)

            subprocess.run(["gcc", "-std=gnu11", "-Wall", "-Wextra", "-Werror", "-Wno-unused-parameter", "-O2",
                            *[f"-I{p}" for p in includes], str(firmware / "tests/test_lf_viking_read.c"),
                            str(src / "rfid/nfctag/lf/protocols/viking.c"),
                            str(src / "rfid/nfctag/lf/utils/manchester.c"), "-o", str(binary)], check=True)
            subprocess.run([str(binary), str(firmware / "tests/fixtures/viking-proxmark3-deadbeef-comparator.bin")], check=True)

            subprocess.run(["gcc", "-std=gnu11", "-Wall", "-Wextra", "-Werror", "-Wno-unused-parameter", "-O2",
                            *[f"-I{p}" for p in includes], str(firmware / "tests/test_lf_idteck_read.c"),
                            str(src / "rfid/nfctag/lf/protocols/idteck.c"),
                            str(src / "rfid/nfctag/lf/utils/psk1.c"), "-lm", "-o", str(binary)], check=True)
            subprocess.run([str(binary), str(firmware / "tests/fixtures/idteck-near-antenna-adc.bin")], check=True)
            subprocess.run(["gcc", "-std=gnu11", "-Wall", "-Wextra", "-Werror", "-Wno-unused-parameter", "-O2",
                            *[f"-I{p}" for p in includes], str(firmware / "tests/test_lf_indala_read.c"),
                            str(src / "rfid/nfctag/lf/protocols/indala.c"),
                            str(src / "rfid/nfctag/lf/utils/psk1.c"), "-lm", "-o", str(binary)], check=True)
            subprocess.run([str(binary)], check=True)
            subprocess.run(["gcc", "-std=gnu11", "-Wall", "-Wextra", "-Werror", "-Wno-unused-parameter", "-O2",
                            *[f"-I{p}" for p in includes], str(firmware / "tests/test_lf_pac_read.c"),
                            str(src / "rfid/nfctag/lf/protocols/pac.c"), "-lm", "-o", str(binary)], check=True)
            subprocess.run([str(binary), *[str(firmware / "tests/fixtures" / name) for name in (
                "pac-ble-ringing-adc.bin", "pac-ble-failed-a1-pcm16.bin", "pac-ble-failed-a2-pcm16.bin",
                "pac-ble-failed-b-pcm16.bin")]], check=True)
        em4x05 = []
        for name in ("lf_em4x05_write.c", "lf_em4x05_data.c", "lf_em410x_data.c"):
            (temp / name).write_bytes((src / "rfid/reader/lf" / name).read_bytes())
            em4x05.append(str(temp / name))
        subprocess.run(["gcc", "-std=gnu11", "-Wall", "-Wextra", "-Werror", "-Wno-unused-parameter", "-O2",
                        *[f"-I{p}" for p in includes], "-I", str(src),
                        str(firmware / "tests/test_lf_em4x05_write.c"), *em4x05,
                        str(src / "rfid/nfctag/lf/protocols/em410x.c"), str(src / "rfid/nfctag/lf/utils/manchester.c"),
                        str(src / "rfid/parity.c"), str(src / "rfid/nfctag/lf/utils/diphase.c"), "-o", str(binary)], check=True)
        subprocess.run([str(binary)], check=True)
        if "--em4x05-only" in sys.argv: return
        subprocess.run(["gcc", "-std=gnu11", "-Wall", "-Wextra", "-Werror", "-Wno-unused-parameter", "-O2",
                        *[f"-I{p}" for p in includes], str(firmware / "tests/test_lf_pyramid_read.c"),
                        str(src / "rfid/nfctag/lf/protocols/pyramid.c"),
                        str(src / "rfid/nfctag/lf/protocols/paradox.c"),
                        str(src / "rfid/nfctag/lf/protocols/fsk_frame.c"), str(src / "rfid/nfctag/lf/utils/fskdemod.c"),
                        "-lm", "-o", str(binary)], check=True)
        subprocess.run([str(binary)], check=True)
        subprocess.run(["gcc", "-std=gnu11", "-Wall", "-Wextra", "-Werror", "-Wno-unused-parameter", "-Wno-sign-compare",
                        "-O2", *[f"-I{p}" for p in includes], str(firmware / "tests/test_lf_fsk_read.c"),
                        *[str(src / "rfid/nfctag/lf/protocols" / name) for name in ("hidprox.c", "wiegand.c", "ioprox.c")],
                        str(src / "rfid/nfctag/lf/utils/fskdemod.c"), str(src / "rfid/parity.c"), str(src / "rfid/hex_utils.c"),
                        "-lm", "-o", str(binary)], check=True)
        subprocess.run([str(binary)], check=True)
        pcf_sources = []
        for name in ("lf_pcf7931_data.c", "lf_reader_generic.c"):
            (temp / name).write_bytes((src / "rfid/reader/lf" / name).read_bytes())
            pcf_sources.append(str(temp / name))
        subprocess.run(["gcc", "-std=gnu11", "-Wall", "-Wextra", "-Werror", "-Wno-unused-parameter", "-O2",
                        "-DPROJECT_CHAMELEON_ULTRA", *[f"-I{p}" for p in includes], "-I", str(src),
                        str(firmware / "tests/test_lf_pcf7931.c"), *pcf_sources, "-o", str(binary)], check=True)
        subprocess.run([str(binary)], check=True)


if __name__ == "__main__":
    main()
