"""Shared Maa recognition and input primitives. Task state stays with callers."""

from dataclasses import dataclass, field

from maa.pipeline import JActionType, JClick, JClickKey, JLongPress, JSwipe

from common import param_dict


def capture_frame(context):
    """A cancelled, failed or empty capture is not evidence of a clear screen."""
    tasker = context.tasker
    if tasker.stopping:
        return None
    job = tasker.controller.post_screencap().wait()
    if tasker.stopping or not job.succeeded:
        return None
    image = job.get()
    return image if image is not None and image.size > 0 else None


def recognize(context, image, name, roi=None):
    """Keep the raw result: negative guards must distinguish a miss from failure."""
    if roi is None:
        return context.run_recognition(name, image)
    override = {name: {"recognition": {"param": {"roi": list(roi)}}}}
    return context.run_recognition(name, image, override)


@dataclass
class FrameChecks:
    checks: list[dict] = field(default_factory=list)
    box: object = None
    reason: str | None = None
    node: str | None = None

    @property
    def passed(self):
        return self.reason is None


def check_frame(context, image, *, required=(), absent=(), check_enabled=False):
    """Short-circuit in priority order. A failed negative probe never means absent."""
    evidence = FrameChecks()
    for names, expected in ((required, True), (absent, False)):
        for name in names:
            if check_enabled:
                node = context.get_node_data(name)
                if not isinstance(node, dict) or not node or node.get("enabled") is False:
                    evidence.reason, evidence.node = "unavailable_check", name
                    return evidence
            result = recognize(context, image, name)
            if result is None:
                evidence.reason, evidence.node = "recognition_unavailable", name
                return evidence
            hit = bool(result.hit)
            evidence.checks.append({"node": name, "hit": hit, "expected": expected})
            if hit != expected:
                evidence.reason = "required_missing" if expected else "remaining_target"
                evidence.node = name
                return evidence
            if expected and evidence.box is None:
                evidence.box = result.box
    return evidence


def find_match(context, image, name, roi=None, *, strict=False):
    """Run one named recognition on the supplied frame and require a hit with a box."""
    result = recognize(context, image, name, roi)
    if result is None:
        if strict:
            raise RuntimeError(f"识别未能启动：{name}")
        return None
    return result if result.hit and result.box is not None else None


def box_center(box) -> tuple[int, int] | None:
    x, y, width, height = map(int, box)
    if width <= 0 or height <= 0:
        return None
    return x + width // 2, y + height // 2


def click_point(context, point, *, hold_ms=0) -> bool:
    """Send input at an exact point. A successful input does not confirm a page change."""
    if context.tasker.stopping:
        return False
    target = tuple(point)
    if hold_ms:
        result = context.run_action_direct(JActionType.LongPress, JLongPress(target=target, duration=hold_ms))
    else:
        result = context.run_action_direct(JActionType.Click, JClick(target=target))
    return result is not None and result.success


def android_back(context) -> bool:
    if context.tasker.stopping:
        return False
    result = context.run_action_direct(JActionType.ClickKey, JClickKey(key=[4]))
    return result is not None and result.success


def recognition_detail(argv) -> dict | None:
    best = getattr(getattr(argv, "reco_detail", None), "best_result", None)
    return param_dict(getattr(best, "detail", None))


def swipe_points(context, start, end, duration_ms) -> bool:
    if context.tasker.stopping:
        return False
    result = context.run_action_direct(
        JActionType.Swipe, JSwipe(begin=tuple(start), end=[tuple(end)], duration=[duration_ms])
    )
    return result is not None and result.success
