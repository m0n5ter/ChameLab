"""Build/run the ISO14443-A emulator against reader anti-clone probes; --build-only skips execution."""
from pathlib import Path
import subprocess
import sys
import tempfile
from test_mifare_recovery import function


def main():
    firmware = Path(__file__).resolve().parents[1]
    rfid = firmware / "application/src/rfid"
    source = (rfid / "nfctag/hf/nfc_14a.c").read_text(encoding="utf-8")
    code = "\n\n".join(function(source, signature) for signature in [
        "void nfc_tag_14a_create_bcc(", "void nfc_tag_14a_append_bcc(", "bool nfc_tag_14a_checks_crc(",
        "uint8_t nfc_tag_14a_wrap_frame(", "uint16_t nfc_tag_14a_unwrap_frame(", "void nfc_tag_14a_data_process("])
    with tempfile.TemporaryDirectory(prefix="chamelab-14a-probe-") as directory:
        temp = Path(directory)
        # nfc_14a.h needs only the standard types from tag_emulation.h
        (temp / "tag_emulation.h").write_text(
            "#pragma once\n#include <stdbool.h>\n#include <stddef.h>\n#include <stdint.h>\n", encoding="utf-8")
        (temp / "nfc_14a_under_test.c").write_text(code, encoding="utf-8")
        binary = temp / "test-nfc-14a-probe"
        subprocess.run([
            "gcc", "-std=c99", "-Wall", "-Wextra", "-Werror", "-O2",
            f"-I{temp}", f"-I{rfid}", f"-I{rfid / 'nfctag/hf'}",
            str(firmware / "tests/test_nfc_14a_probe.c"), str(rfid / "byte_mirror.c"), str(rfid / "crc_utils.c"),
            "-o", str(binary),
        ], check=True)
        if "--build-only" not in sys.argv:
            subprocess.run([str(binary)], check=True)


if __name__ == "__main__":
    main()
