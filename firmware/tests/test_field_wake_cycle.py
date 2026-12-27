"""Check native LF profile persistence across tag_mode_enter and HF Each-tap switching on field wake-up.

Usage: python3 firmware/tests/test_field_wake_cycle.py (requires gcc).
"""
from pathlib import Path
import subprocess
import tempfile
from test_mifare_recovery import function


def main():
    firmware = Path(__file__).resolve().parents[1]
    src = firmware / "application/src"
    rfid_main = (src / "rfid_main.c").read_text(encoding="utf-8")
    tag_emu = (src / "rfid/nfctag/tag_emulation.c").read_text(encoding="utf-8")
    lf_tag = (src / "rfid/nfctag/lf/lf_tag_em.c").read_text(encoding="utf-8")

    extracted = "\n\n".join([
        function(lf_tag, "static void lf_field_lost("),
        function(lf_tag, "static void lpcomp_event_handler("),
        function(lf_tag, "int lf_tag_data_loadcb("),
        function(lf_tag, "bool lf_tag_load_profile_list("),
        function(lf_tag, "void lf_tag_clear_profile_state("),
        function(lf_tag, "bool lf_tag_has_pwm_seq("),
        function(lf_tag, "bool lf_tag_restore_profile_sequence("),
        function(lf_tag, "void lf_tag_profile_process("),
        function(tag_emu, "static void hf_cycle_timer_handler("),
        function(tag_emu, "void tag_emulation_restore_lf_sequence("),
        function(tag_emu, "static bool hf_cycle_load_card("),
        function(tag_emu, "void tag_emulation_on_hf_field_detected("),
        function(tag_emu, "void tag_emulation_on_hf_frame_activity("),
        function(tag_emu, "void tag_emulation_on_hf_field_lost("),
        function(tag_emu, "void tag_emulation_cycle_process("),
        function(tag_emu, "void tag_emulation_get_hf_profile_pos("),
        function(rfid_main, "void tag_mode_enter("),
    ])

    with tempfile.TemporaryDirectory(prefix="chamelab-field-wake-cycle-") as directory:
        temp = Path(directory)
        (temp / "field_wake_cycle_under_test.c").write_text(extracted, encoding="utf-8")
        binary = temp / "test-field-wake-cycle"
        subprocess.run([
            "gcc", "-std=c99", "-Wall", "-Wextra", "-Werror", "-O2",
            f"-I{temp}", f"-I{src / 'rfid/nfctag'}",
            str(firmware / "tests/test_field_wake_cycle.c"),
            "-o", str(binary),
        ], check=True)
        subprocess.run([str(binary)], check=True)


if __name__ == "__main__":
    main()
