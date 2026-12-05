"""Build/run production state-event tracking without hardware; --build-only skips execution."""
from pathlib import Path
import subprocess
import sys
import tempfile


def main():
    firmware = Path(__file__).resolve().parents[1]
    source = firmware / "application/src"
    module = (source / "utils/device_state.c").read_text(encoding="utf-8")
    module = "\n".join(line for line in module.splitlines() if not line.startswith("#include"))
    with tempfile.TemporaryDirectory(prefix="chamelab-device-state-") as directory:
        temp = Path(directory)
        (temp / "device_state_under_test.c").write_text(module, encoding="utf-8")
        binary = temp / "device-state"
        subprocess.run([
            "gcc", "-std=c99", "-Wall", "-Wextra", "-Werror", "-O2",
            f"-I{temp}", f"-I{source}", f"-I{source / 'utils'}",
            str(firmware / "tests/test_device_state.c"),
            str(source / "utils/battery_health.c"), "-o", str(binary),
        ], check=True)
        if "--build-only" not in sys.argv:
            subprocess.run([str(binary)], check=True)


if __name__ == "__main__":
    main()
