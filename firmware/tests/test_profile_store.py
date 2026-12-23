"""Exercise manual profile snapshots with FDS capacity limits and injected write failures."""
from pathlib import Path
import subprocess
import tempfile

firmware = Path(__file__).resolve().parents[1]
source = firmware / "application/src"
with tempfile.TemporaryDirectory(prefix="manual-profiles-") as directory:
    temp = Path(directory)
    (temp / "fds.h").write_text("""#pragma once
#include <stdint.h>
#include <stdbool.h>
typedef uint32_t ret_code_t;
#define NRF_SUCCESS 0
#define NRF_ERROR_INVALID_PARAM 7
#define NRF_ERROR_INVALID_STATE 8
#define NRF_ERROR_INVALID_DATA 11
#define NRF_ERROR_BUSY 17
#define FDS_ERR_NOT_FOUND 100
#define FDS_ERR_NO_SPACE_IN_FLASH 101
typedef struct { uint16_t record_key, length_words, file_id, crc; uint32_t record_id; } fds_header_t;
typedef struct { fds_header_t const *p_header; void const *p_data; } fds_flash_record_t;
typedef struct { unsigned index; } fds_record_desc_t;
typedef struct { unsigned index; } fds_find_token_t;
ret_code_t fds_record_find(uint16_t, uint16_t, fds_record_desc_t *, fds_find_token_t *);
ret_code_t fds_record_find_in_file(uint16_t, fds_record_desc_t *, fds_find_token_t *);
ret_code_t fds_record_open(fds_record_desc_t *, fds_flash_record_t *);
ret_code_t fds_record_close(fds_record_desc_t *);
""")
    (temp / "bsp_wdt.h").write_text('void bsp_wdt_feed(void);\n')
    binary = temp / "test-profile-store"
    subprocess.run([
        "gcc", "-std=c99", "-Wall", "-Wextra", "-Werror", "-fsanitize=address,undefined", "-g",
        f"-I{temp}", f"-I{source / 'utils'}", f"-I{source / 'rfid/nfctag'}",
        f"-I{source / 'rfid/nfctag/hf'}", f"-I{source / 'rfid/nfctag/lf'}",
        str(source / "rfid/nfctag/profile_store.c"),
        str(source / "rfid/nfctag/hf/hf_compact_record.c"),
        str(source / "rfid/nfctag/lf/lf_cycle_record.c"),
        str(firmware / "tests/test_profile_store.c"), "-o", str(binary)
    ], check=True)
    subprocess.run([str(binary)], check=True)
