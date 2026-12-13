"""Alchemy click guards and per-order retry accounting; navigation stays in Pipeline."""

import re
import time
from dataclasses import dataclass, field

from bootstrap import configure_runtime

configure_runtime()

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition

from common import safe_json_loads
from maa_ops import box_center, click_point


@dataclass
class AlchemySession:
    attempts: dict[tuple[int, int, int], int] = field(default_factory=dict)
    total: int | None = None
    remaining: int | None = None
    navigation_clicked_at: dict[str, float] = field(default_factory=dict)


_SESSIONS: dict[str, AlchemySession] = {}
ATTEMPT_LIMIT = 3
# Maa context actions use the project's 720x1280 logical screen and scale to
# the device. Manual observation opened the drawer at (45, 628); this is
# (6.25% width, 49.0625% height), independent of the desktop window or hero art.
DRAWER_POINT_RATIO = (45 / 720, 628 / 1280)
DRAWER_POINT = tuple(round(ratio * size) for ratio, size in zip(DRAWER_POINT_RATIO, (720, 1280)))


def _session(context):
    return _SESSIONS[context.tasker.controller.uuid]


def _hit(context, image, node):
    result = context.run_recognition(node, image)
    return result if result is not None and result.hit else None


def _overview(context, image):
    controls = _hit(context, image, "__DailyAlchemyOrdersOverviewControls")
    if controls is None or controls.box is None:
        return None, {"reason": "not_alchemy_overview"}
    count = _hit(context, image, "__DailyAlchemyOrdersCount")
    text = " ".join(getattr(item, "text", "") for item in (count.all_results or [])) if count else ""
    match = re.fullmatch(r"订单\s*(0|[1-9][0-9]*)\s*/\s*([1-9][0-9]*)", text.strip())
    if not match:
        return None, {"reason": "order_count_unconfirmed", "text": text}
    remaining, total = map(int, match.groups())
    detail = {"remaining": remaining, "total": total}
    if remaining > total:
        return None, {**detail, "reason": "invalid_order_count"}
    return controls.box, detail


def _delivery(context, image):
    session = _session(context)
    box, detail = _overview(context, image)
    if box is None:
        return None, detail
    remaining, total = detail["remaining"], detail["total"]
    detail["limit"] = ATTEMPT_LIMIT
    if remaining == 0:
        return None, {**detail, "reason": "no_orders"}
    if session.total is not None and (total != session.total or remaining > session.remaining):
        return None, {**detail, "reason": "order_count_changed_unexpectedly"}
    marker = _hit(context, image, "__DailyAlchemyOrdersDeliverable")
    if marker is None or marker.box is None:
        return None, {**detail, "reason": "no_deliverable_marker"}

    # The strip is not scrolled by this task. Count retries by visible card
    # position within the same order count, so one stalled card cannot block its neighbors.
    candidates = []
    for result in marker.filtered_results:
        x, y, width, height = map(int, result.box)
        if width <= 0 or height <= 0:
            continue
        slot = x // 180
        used = session.attempts.get((total, remaining, slot), 0)
        if used < ATTEMPT_LIMIT:
            candidates.append((used, slot, x + width // 2 + 67, y + height // 2 + 76))
    if not candidates:
        return None, {**detail, "reason": "visible_card_attempt_limit"}
    used, slot, x, y = min(candidates)
    return (x - 8, y - 8, 16, 16), {**detail, "attempt": used + 1, "slot": slot, "point": (x, y)}


@AgentServer.custom_action("DailyAlchemyInitialize")
class DailyAlchemyInitialize(CustomAction):
    def run(self, context, argv):
        try:
            _SESSIONS[context.tasker.controller.uuid] = AlchemySession()
            return True
        except Exception as error:
            print(f"[炼金] 初始化失败：{error}", flush=True)
            return False


@AgentServer.custom_recognition("DailyAlchemyOverview")
class DailyAlchemyOverview(CustomRecognition):
    def analyze(self, context, argv):
        try:
            box, detail = _overview(context, argv.image)
            return CustomRecognition.AnalyzeResult(box=box, detail=detail)
        except Exception as error:
            return CustomRecognition.AnalyzeResult(box=None, detail={"reason": "overview_error", "error": str(error)})


@AgentServer.custom_recognition("DailyAlchemyOrderTarget")
class DailyAlchemyOrderTarget(CustomRecognition):
    def analyze(self, context, argv):
        try:
            box, detail = _delivery(context, argv.image)
            return CustomRecognition.AnalyzeResult(box=box, detail=detail)
        except Exception as error:
            return CustomRecognition.AnalyzeResult(box=None, detail={"reason": "order_recognition_error", "error": str(error)})


@AgentServer.custom_action("DailyAlchemyClickCurrent")
class DailyAlchemyClickCurrent(CustomAction):
    def run(self, context, argv):
        try:
            raw = argv.custom_action_param
            param = safe_json_loads(raw, {}) if isinstance(raw, str) else raw
            target = param.get("target") if isinstance(param, dict) else None
            if target not in ("DailyAlchemyOrdersOpenAlchemy", "DailyAlchemyOrdersOpenDrawer", "delivery"):
                return False
            # Reuse the active controller, including its configured capture method.
            # The page may have changed during the native pre-click stability wait.
            capture = context.tasker.controller.post_screencap().wait()
            if not capture.succeeded:
                return False
            image = context.tasker.controller.cached_image
            if target == "delivery":
                box, detail = _delivery(context, image)
            elif target == "DailyAlchemyOrdersOpenDrawer":
                ready = _hit(context, image, target)
                box = (*DRAWER_POINT, 1, 1) if ready else None
                detail = {"reason": "drawer_closed_guard_not_matched"}
            else:
                result = _hit(context, image, target)
                box = result.box if result else None
                detail = {"reason": "drawer_icon_or_home_guard_not_matched"}
            if box is None:
                print(f"[炼金] 点击前复核未通过，目标={target}，原因={detail.get('reason')}，等待重新识别。", flush=True)
                return True
            point = box_center(box)
            if point is None:
                return False
            if target == "delivery":
                session = _session(context)
                previous = session.remaining
                remaining, total = detail["remaining"], detail["total"]
                # Reserve before issuing input; uncertain responses cannot replenish retries.
                slot = detail["slot"]
                session.attempts[(total, remaining, slot)] = detail["attempt"]
                session.total, session.remaining = total, remaining
                if previous is not None and remaining < previous:
                    print(f"[炼金] 已确认订单减少：{previous} → {remaining}。", flush=True)
                print(
                    f"[炼金] 剩余订单{remaining}/{total}，点击可见第{slot + 1}栏卡片中心{detail['point']}，"
                    f"本栏第{detail['attempt']}/{ATTEMPT_LIMIT}次尝试。",
                    flush=True,
                )
            else:
                session = _session(context)
                now = time.monotonic()
                if now - session.navigation_clicked_at.get(target, float("-inf")) < 3.0:
                    # Entry animations can retain the old button briefly. Give the
                    # previous input time to switch pages, then recognize again.
                    return True
                session.navigation_clicked_at[target] = now
                if target == "DailyAlchemyOrdersOpenDrawer":
                    print(
                        f"[炼金] 已确认主页且无已知遮挡，点击左侧抽屉固定点{DRAWER_POINT}"
                        "（720×1280基准；宽6.25%、高49.0625%），随后重新识别炼金图标。",
                        flush=True,
                    )
                else:
                    print(f"[炼金] 已复核展开的抽屉，点击炼金图标中心{point}。", flush=True)
            return click_point(context, point)
        except Exception as error:
            print(f"[炼金] 点击前复核失败：{error}", flush=True)
            return False
