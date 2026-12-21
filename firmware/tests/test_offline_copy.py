"""Check radio ownership when copying or cycling slots with production button handlers.

Usage: python3 firmware/tests/test_offline_copy.py [--check-regression] (requires gcc).
"""
from pathlib import Path
import subprocess
import sys
import tempfile
from contextlib import nullcontext
from test_mifare_recovery import function


def main():
    firmware = Path(__file__).resolve().parents[1]
    src = firmware / "application/src"
    source = (src / "app_main.c").read_text(encoding="utf-8")
    modes = (src / "rfid_main.c").read_text(encoding="utf-8")
    slots = (src / "rfid/nfctag/tag_emulation.c").read_text(encoding="utf-8")
    handlers = function(modes, "void tag_mode_enter(") + "\n\n"
    handlers += function(slots, "ret_code_t tag_emulation_change_slot(") + "\n\n"
    handlers += "\n\n".join(function(source, signature) for signature in [
        "static uint8_t read_button_mask(",
        "static void cycle_slot(",
        "static void timer_button_event_handle(",
        "static void offline_copy_set_nick(", "static bool btn_fn_copy_lf(",
        "static void btn_fn_copy_ic_uid("])
    emit = sys.argv[sys.argv.index("--emit-dir") + 1] if "--emit-dir" in sys.argv else None
    with nullcontext(emit) if emit else tempfile.TemporaryDirectory(prefix="chamelab-offline-copy-") as directory:
        temp = Path(directory)
        temp.mkdir(parents=True, exist_ok=True)
        generated = temp / "offline_copy_under_test.c"
        generated.write_text(handlers, encoding="utf-8")
        binary = temp / "test-offline-copy"
        build = ["gcc", "-std=c99", "-Wall", "-Wextra", "-Werror", "-O2",
                 f"-I{temp}", f"-I{src}", f"-I{src / 'rfid/nfctag'}", f"-I{src / 'utils'}",
                 str(firmware / "tests/test_offline_copy.c"), str(src / "utils/wake_lock.c"),
                 "-o", str(binary)]
        subprocess.run(build, check=True)
        if "--build-only" in sys.argv: return
        subprocess.run([str(binary)], check=True)
        if "--check-regression" in sys.argv:
            # Reintroduce the old unconditional restart while PWM0 belongs to the reader.
            broken = handlers.replace(
                "    bool copied_hf = btn_fn_copy_hf(",
                "    tag_emulation_sense_run();\n    bool copied_hf = btn_fn_copy_hf(")
            assert broken != handlers
            generated.write_text(broken, encoding="utf-8")
            subprocess.run(build, check=True)
            failed = subprocess.run([str(binary)], capture_output=True)
            assert failed.returncode != 0 and b"tag_emulation_sense_run" in failed.stderr, failed.stderr
            print("Regression control: restarting emulation before reader shutdown fails.")
            broken = handlers.replace(
                "tag_emulation_change_slot(slot_new, get_device_mode() != DEVICE_MODE_READER)",
                "tag_emulation_change_slot(slot_new, true)")
            assert broken != handlers
            generated.write_text(broken, encoding="utf-8")
            subprocess.run(build, check=True)
            failed = subprocess.run([str(binary)], capture_output=True)
            assert failed.returncode != 0 and b"tag_emulation_sense_run" in failed.stderr, failed.stderr
            print("Regression control: cycling slots must not start emulation in reader mode.")


if __name__ == "__main__":
    main()
