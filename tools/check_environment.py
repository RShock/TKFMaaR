"""Check version alignment without connecting to a device."""

import argparse
from importlib.metadata import version
import os
from pathlib import Path
import sys

import yaml

from runtime_versions import ROOT, maafw_version


def check_environment(*, load_resource: bool = False, native_dir: Path | None = None) -> None:
    pinned = maafw_version()
    workflow = yaml.safe_load((ROOT / ".github/workflows/install.yml").read_text(encoding="utf-8"))
    build = workflow["env"]
    python_version = (ROOT / ".python-version").read_text().strip()
    checks = {
        "installed maafw": (version("maafw").removeprefix("v"), pinned),
        "build Python": (str(build["PYTHON_VERSION"]), python_version),
        "Python interpreter": (f"{sys.version_info.major}.{sys.version_info.minor}", python_version),
        "build Python ABI": (str(build["PYTHON_ABI"]), f"cp{python_version.replace('.', '')}"),
    }
    if native_dir is not None:
        os.environ["MAAFW_BINARY_PATH"] = str(native_dir.resolve(strict=True))
    from maa.library import Library

    if native_dir is not None and Path(Library.framework_libpath).resolve().parent != native_dir.resolve():
        raise ValueError(f"MaaFramework loaded outside the requested native directory: {Library.framework_libpath}")
    checks["loaded native runtime"] = (Library.version().removeprefix("v"), pinned)
    failures = []
    for name, (actual, expected) in checks.items():
        print(f"{name}: {actual} (expected {expected})")
        if actual != expected:
            failures.append(name)
    if failures:
        raise ValueError(f"Version mismatch: {', '.join(failures)}")
    print(f"Native library: {Library.framework_libpath}")
    print(f"Build frontend: {build['MFAA_VERSION']} (GUI compatibility requires a packaged app test)")
    if load_resource:
        from maa.resource import Resource
        from maa.tasker import Tasker

        Tasker.set_log_dir(ROOT / "debug/environment")
        resource = Resource()
        job = resource.post_bundle(ROOT / "assets/resource").wait()
        if not job.succeeded or not resource.loaded:
            raise ValueError("Resource bundle failed to load")
        print("Resource bundle loaded (no device actions)")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--load-resource", action="store_true")
    parser.add_argument("--native-dir", type=Path, help="Check the native runtime shared with the frontend")
    args = parser.parse_args()
    try:
        check_environment(load_resource=args.load_resource, native_dir=args.native_dir)
    except Exception as exc:
        print(f"Environment check failed: {exc}")
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
