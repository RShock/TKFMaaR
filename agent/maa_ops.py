"""Shared Maa recognition and input primitives. Task state stays with callers."""

from maa.pipeline import JActionType, JClick, JClickKey, JLongPress


def find_match(context, image, name, roi=None, *, strict=False):
    """Run one named recognition on the supplied frame and require a hit with a box."""
    if roi is None:
        result = context.run_recognition(name, image)
    else:
        override = {name: {"recognition": {"param": {"roi": list(roi)}}}}
        result = context.run_recognition(name, image, override)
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
    target = tuple(point)
    if hold_ms:
        result = context.run_action_direct(JActionType.LongPress, JLongPress(target=target, duration=hold_ms))
    else:
        result = context.run_action_direct(JActionType.Click, JClick(target=target))
    return result is not None and result.success


def android_back(context) -> bool:
    result = context.run_action_direct(JActionType.ClickKey, JClickKey(key=[4]))
    return result is not None and result.success
