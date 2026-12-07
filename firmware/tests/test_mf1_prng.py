"""Build/run actual MF1 nonce, config migration and wire handlers without RF hardware.

Use --build-only for compilation verification without running the tests.
"""
from pathlib import Path
from contextlib import nullcontext
import re
import subprocess
import sys
import tempfile
from test_mifare_recovery import function


def declaration(source, name):
    pattern = r"typedef\s+(?:enum|struct)\s+(?:__attribute__\(\(aligned\(4\)\)\)\s*)?\{[^}]*\}\s*" + name + r";"
    match = re.search(pattern, source)
    if match is None:
        raise ValueError(name)
    return match.group(0)


def main():
    firmware = Path(__file__).resolve().parents[1]
    hf = firmware / "application/src/rfid/nfctag/hf"
    header = (hf / "nfc_mf1.h").read_text(encoding="utf-8")
    tag_header = (hf / "nfc_14a.h").read_text(encoding="utf-8")
    source = (hf / "nfc_mf1.c").read_text(encoding="utf-8")
    commands = (firmware / "application/src/app_cmd.c").read_text(encoding="utf-8")
    config = declaration(header, "nfc_tag_mf1_configure_t")
    legacy = config.replace("legacy_shifted_nonce", "reserved1").replace("nfc_tag_mf1_configure_t", "legacy_config_t")
    shifted = config.replace("nfc_tag_mf1_configure_t", "shifted_config_t").replace(
        "uint8_t reserved3;\n}", "uint8_t reserved3;\n    uint8_t static_nonce[4];\n}"
    )
    info = declaration(header, "nfc_tag_mf1_information_t")
    types = [declaration(header, "nfc_tag_mf1_write_mode_t")]
    types += [declaration(tag_header, name) for name in ["nfc_tag_14a_uid_size", "nfc_14a_ats_t", "nfc_tag_14a_coll_res_entity_t"]]
    types += [
        config,
        legacy,
        shifted,
        info,
        info.replace("nfc_tag_mf1_configure_t", "legacy_config_t").replace("nfc_tag_mf1_information_t", "legacy_information_t"),
        info.replace("nfc_tag_mf1_configure_t", "shifted_config_t").replace("nfc_tag_mf1_information_t", "shifted_information_t"),
    ]
    preamble = [
        "#define MF1_STATIC_NONCE_MAGIC_0  0x5A",
        "#define MF1_STATIC_NONCE_MAGIC_1  0xA5",
        "#define MF1_STATIC_NONCE_EXT_SIZE 6",
        "static uint8_t m_static_nonce[4] = {0x01, 0x02, 0x03, 0x04};",
        "static int get_block_max_by_tag_type(tag_specific_type_t tag_type);",
    ]
    signatures = ["static int get_block_max_by_tag_type(", "static int get_base_information_size_by_tag_type(",
                  "static int get_information_size_by_tag_type(", "static uint8_t *get_static_nonce_ext(",
                  "void nfc_tag_mf1_set_static_nonce_ram(", "void nfc_tag_mf1_write_static_nonce_to_buffer(",
                  "bool nfc_tag_mf1_normalize_buffer(",
                  "int nfc_tag_mf1_data_loadcb(", "void nfc_tag_mf1_set_prng_type(",
                  "uint8_t nfc_tag_mf1_get_prng_type(", "void nfc_tag_mf1_set_static_nonce(",
                  "uint32_t nfc_tag_mf1_get_static_nonce(", "void nfc_tag_mf1_random_nonce("]
    emit = sys.argv[sys.argv.index("--emit-dir") + 1] if "--emit-dir" in sys.argv else None
    with nullcontext(emit) if emit else tempfile.TemporaryDirectory() as temp_dir:
        temp = Path(temp_dir)
        temp.mkdir(parents=True, exist_ok=True)
        (temp / "mf1_prng_types.h").write_text("\n\n".join(types), encoding="utf-8")
        functions = preamble + [function(source, signature) for signature in signatures]
        functions += [function(commands, signature) for signature in [
            "static data_frame_tx_t *cmd_processor_mf1_get_prng_type(",
            "static data_frame_tx_t *cmd_processor_mf1_set_prng_type("]]
        (temp / "mf1_prng_under_test.c").write_text("\n\n".join(functions), encoding="utf-8")
        if emit:
            print("Emitted MF1 PRNG checks for compilation.")
            return
        for short_enums in [True, False]:
            binary = temp / ("test-mf1-prng-short" if short_enums else "test-mf1-prng")
            build = ["gcc", "-std=c11", "-Wall", "-Wextra", "-Werror", "-Wno-unused-parameter", "-O2", f"-I{temp}"]
            if short_enums:
                build.append("-fshort-enums")
            subprocess.run(build + [str(firmware / "tests/test_mf1_prng.c"), "-o", str(binary)], check=True)
            if "--build-only" not in sys.argv:
                subprocess.run([str(binary)], check=True)
        print("MF1 PRNG host checks compiled for both enum layouts." if "--build-only" in sys.argv else "MF1 PRNG host checks passed.")


if __name__ == "__main__":
    main()
