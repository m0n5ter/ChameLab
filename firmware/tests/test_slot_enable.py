"""Check the production slot-enable handler without Nordic hardware.

Use --build-only to compile without running, or --emit-dir DIR to compile elsewhere.
"""
from contextlib import nullcontext
from pathlib import Path
import subprocess
import sys
import tempfile
from test_mifare_recovery import function


def main():
    firmware = Path(__file__).resolve().parents[1]
    source = (firmware / "application/src/app_cmd.c").read_text(encoding="utf-8")
    emit = sys.argv[sys.argv.index("--emit-dir") + 1] if "--emit-dir" in sys.argv else None
    with nullcontext(emit) if emit else tempfile.TemporaryDirectory() as directory:
        temp = Path(directory)
        temp.mkdir(parents=True, exist_ok=True)
        (temp / "slot_enable_under_test.c").write_text(
            function(source, "static data_frame_tx_t *cmd_processor_set_slot_enable("), encoding="utf-8")
        if emit:
            return
        binary = temp / "test-slot-enable"
        subprocess.run(["gcc", "-std=c99", "-Wall", "-Wextra", "-Werror", "-Wno-unused-parameter",
                        f"-I{temp}", str(firmware / "tests/test_slot_enable.c"), "-o", str(binary)], check=True)
        if "--build-only" not in sys.argv:
            subprocess.run([str(binary)], check=True)


if __name__ == "__main__":
    main()
