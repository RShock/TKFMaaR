"""Read the MaaFramework version shared by the SDK and native tooling."""

from pathlib import Path
import re


ROOT = Path(__file__).resolve().parent.parent


def maafw_version() -> str:
    requirements = (ROOT / "tools/requirements.txt").read_text(encoding="utf-8")
    pins = re.findall(r"^maafw==([0-9]+\.[0-9]+\.[0-9]+)$", requirements, re.MULTILINE)
    if len(pins) != 1:
        raise ValueError("tools/requirements.txt must contain exactly one maafw==X.Y.Z pin")
    return pins[0]


if __name__ == "__main__":
    print(maafw_version())
