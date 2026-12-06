"""Build and run the production LF profile-record codec without Nordic hardware."""
from pathlib import Path
import subprocess
import sys
import tempfile


def main():
    firmware = Path(__file__).resolve().parents[1]
    source = firmware / "application/src"
    with tempfile.TemporaryDirectory(prefix="chamelab-lf-profile-") as directory:
        binary = Path(directory) / "lf-profile-record"
        subprocess.run([
            "gcc", "-std=c99", "-Wall", "-Wextra", "-Werror", "-O2",
            f"-I{source / 'rfid/nfctag'}",
            f"-I{source / 'rfid/nfctag/lf'}",
            str(firmware / "tests/test_lf_profile_record.c"),
            str(source / "rfid/nfctag/lf/lf_profile_record.c"),
            str(source / "rfid/nfctag/lf/lf_emulation_timing.c"),
            "-o", str(binary),
        ], check=True)
        if "--build-only" not in sys.argv:
            subprocess.run([str(binary)], check=True)


if __name__ == "__main__":
    main()
