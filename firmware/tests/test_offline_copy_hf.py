"""Build/run actual offline HF copy and type discovery; --build-only skips execution."""
from pathlib import Path
from contextlib import nullcontext
import re
import subprocess
import sys
import tempfile
from test_mifare_recovery import function


def main():
    firmware = Path(__file__).resolve().parents[1]
    src = firmware / "application/src"
    source = (src / "app_main.c").read_text(encoding="utf-8")
    reader = (src / "rfid/reader/hf/rc522.h").read_text(encoding="utf-8")
    picc = re.search(r"typedef struct \{[^}]*\} PACKED picc_14a_tag_t;", reader).group(0)
    handlers = "\n\n".join(function(source, signature) for signature in [
        "static tag_specific_type_t offline_copy_hf_type(", "static tag_specific_type_t scan_button_hf("])
    emit = sys.argv[sys.argv.index("--emit-dir") + 1] if "--emit-dir" in sys.argv else None
    with nullcontext(emit) if emit else tempfile.TemporaryDirectory(prefix="chamelab-hf-copy-") as directory:
        temp = Path(directory)
        temp.mkdir(parents=True, exist_ok=True)
        (temp / "offline_copy_picc_type.h").write_text(picc, encoding="utf-8")
        (temp / "offline_copy_hf_under_test.c").write_text(handlers, encoding="utf-8")
        binary = temp / "test-offline-copy-hf"
        subprocess.run([
            "gcc", "-std=c99", "-Wall", "-Wextra", "-Werror", "-O2", "-fshort-enums",
            f"-I{temp}", f"-I{src}", f"-I{src / 'rfid/nfctag'}", f"-I{src / 'rfid/nfctag/hf'}", f"-I{src / 'utils'}",
            str(firmware / "tests/test_offline_copy_hf.c"), "-o", str(binary),
        ], check=True)
        if "--build-only" not in sys.argv:
            subprocess.run([str(binary)], check=True)


if __name__ == "__main__":
    main()
