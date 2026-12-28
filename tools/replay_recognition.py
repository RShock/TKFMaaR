"""Replay named Maa recognitions on saved device frames, without a live controller or game actions."""

import argparse
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import time

import numpy as np
from PIL import Image
from maa.controller import CustomController
from maa.custom_action import CustomAction
from maa.define import LoggingLevelEnum
from maa.resource import Resource
from maa.tasker import Tasker


ROOT = Path(__file__).resolve().parents[1]
BUNDLE = ROOT / "assets/resource"
LOGS = ROOT / "debug/recognition-replay"
ENTRY = "ReplayRecognitionOnly"


class FrameController(CustomController):
    """The Python runtime may not ship MaaDbgControlUnit. Reject all input by design."""

    def __init__(self, path):
        super().__init__()
        with Image.open(path) as frame:
            self.image = np.asarray(frame.convert("RGB"))[:, :, ::-1].copy()

    def connect(self):
        return True

    def request_uuid(self):
        return "offline-replay"

    def screencap(self):
        return self.image

    def reject(self, *args):
        return False

    start_app = stop_app = click = swipe = touch_down = touch_move = touch_up = reject
    click_key = input_text = key_down = key_up = reject


class Probe(CustomAction):
    def __init__(self, checks):
        super().__init__()
        self.checks = checks
        self.passed = False

    def run(self, context, argv):
        frame = context.tasker.controller.post_screencap().wait().get()
        if frame is None or frame.shape[:2] != (1280, 720):
            raise ValueError("Expected portrait device frame normalized to 720x1280")
        passed = True
        for node, expected in self.checks:
            result = context.run_recognition(node, frame)
            ok = result is not None and result.hit == expected
            box = result.box if result is not None and result.hit else None
            print(f"  {'PASS' if ok else 'FAIL'} {node} expected={expected} box={box}", flush=True)
            passed &= ok
        self.passed = passed
        return True


def replay(frames, checks):
    LOGS.mkdir(parents=True, exist_ok=True)
    Tasker.set_log_dir(LOGS)
    Tasker.set_stdout_level(LoggingLevelEnum.Error)
    resource = Resource()
    if not resource.post_bundle(BUNDLE).wait().succeeded:
        raise RuntimeError("Cannot load project resources")
    probe = Probe(checks)
    if not resource.register_custom_action(ENTRY, probe):
        raise RuntimeError("Cannot register recognition probe")
    with tempfile.TemporaryDirectory(dir=LOGS) as temp:
        path = Path(temp) / "probe.json"
        path.write_text(json.dumps({ENTRY: {"action": {"type": "Custom", "param": {"custom_action": ENTRY}}}}))
        if not resource.post_pipeline(path).wait().succeeded:
            raise RuntimeError("Cannot load recognition probe")
    passed = True
    for frame in frames:
        if not frame.is_file():
            raise FileNotFoundError(frame)
        print(frame.name, flush=True)
        controller = FrameController(frame)
        if not controller.post_connection().wait().succeeded or not controller.set_screenshot_target_short_side(720):
            raise RuntimeError("Cannot open device frame")
        tasker = Tasker()
        probe.passed = False
        if not tasker.bind(resource, controller) or not tasker.post_task(ENTRY).wait().succeeded:
            raise RuntimeError("Probe execution failed")
        passed &= probe.passed
    return passed


def fingerprint():
    return tuple((p, p.stat().st_mtime_ns) for folder in ("pipeline", "image") for p in (BUNDLE / folder).rglob("*"))


def watch(args):
    # A new process per revision avoids stale templates or merged Pipeline overrides.
    deadline = time.monotonic() + args.watch
    command = [sys.executable, __file__, *map(str, args.frames)]
    for option, nodes in (("--hit", args.hit), ("--miss", args.miss)):
        for node in nodes:
            command.extend([option, node])
    previous = None
    while time.monotonic() < deadline:
        current = fingerprint()
        if current != previous:
            previous = current
            try:
                result = subprocess.run(command, timeout=min(60, max(1, deadline - time.monotonic())))
            except subprocess.TimeoutExpired:
                print("Replay timed out", flush=True)
                return False
            if result.returncode == 0:
                return True
            print("Waiting for a resource change before retrying...", flush=True)
        time.sleep(1)
    return False


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("frames", type=Path, nargs="+")
    parser.add_argument("--hit", action="append", default=[])
    parser.add_argument("--miss", action="append", default=[])
    parser.add_argument("--watch", type=int, default=0, help="Retry failed checks on resource edits for up to N seconds")
    args = parser.parse_args()
    if not (args.hit or args.miss) or set(args.hit) & set(args.miss) or args.watch < 0:
        parser.error("Provide non-conflicting --hit/--miss checks and a nonnegative timeout")
    checks = [(node, True) for node in args.hit] + [(node, False) for node in args.miss]
    sys.exit(0 if (watch(args) if args.watch else replay(args.frames, checks)) else 1)
