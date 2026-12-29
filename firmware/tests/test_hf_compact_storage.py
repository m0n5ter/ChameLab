"""Compile the actual HF structures and storage adapter with an in-memory FDS stub."""
from pathlib import Path
import subprocess
import tempfile
from test_mifare_recovery import function


source = Path(__file__).resolve().parents[1] / "application/src"
with tempfile.TemporaryDirectory(prefix="hf-storage-") as directory:
    temp = Path(directory)
    (temp / "app_util.h").write_text("""#pragma once
#define PACKED __attribute__((packed))
#define ALIGN_U32 __attribute__((aligned(4)))
#define STATIC_ASSERT(x) _Static_assert(x, #x)
""")
    (temp / "utils.h").write_text('#pragma once\n#include "app_util.h"\n')
    (temp / "sdk_errors.h").write_text("""#pragma once
#include <stdint.h>
typedef uint32_t ret_code_t;
#define NRF_SUCCESS 0
#define NRF_ERROR_INVALID_DATA 11
""")
    (temp / "fds.h").write_text("""#pragma once
#include <stdbool.h>
#include "sdk_errors.h"
typedef struct { uint16_t length_words; } fds_header_t;
typedef struct { fds_header_t const *p_header; void const *p_data; } fds_flash_record_t;
typedef struct { unsigned unused; } fds_record_desc_t;
typedef struct { unsigned unused; } fds_find_token_t;
ret_code_t fds_record_find(uint16_t, uint16_t, fds_record_desc_t *, fds_find_token_t *);
ret_code_t fds_record_open(fds_record_desc_t *, fds_flash_record_t *);
ret_code_t fds_record_close(fds_record_desc_t *);
""")
    tag_emulation = (source / "rfid/nfctag/tag_emulation.c").read_text(encoding="utf-8")
    extracted = "\n\n".join(function(tag_emulation, signature) for signature in (
        "void tag_emulation_capture_hf_settings(",
        "static void apply_hf_settings(",
        "static void migrate_hf_settings(",
        "static void tag_emulation_migrate_slot_config_v10_to_v11(",
    ))
    (temp / "slot_settings_under_test.c").write_text(extracted, encoding="utf-8")
    binary = temp / "test-hf-storage"
    subprocess.run([
        "gcc", "-std=c99", "-fshort-enums", "-Wall", "-Wextra", "-Werror",
        "-fsanitize=address,undefined", "-g", f"-I{temp}",
        f"-I{source / 'utils'}", f"-I{source / 'rfid/nfctag'}",
        f"-I{source / 'rfid/nfctag/hf'}",
        str(source / "rfid/nfctag/hf/hf_compact_record.c"),
        str(source / "rfid/nfctag/hf/hf_compact_storage.c"),
        str(source.parents[1] / "tests/test_hf_compact_storage.c"), "-o", str(binary)
    ], check=True)
    subprocess.run([str(binary)], check=True)
