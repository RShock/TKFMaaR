"""Plan bounded training inputs and reconcile their effects; Pipeline owns navigation."""

import math
import re
import time
from dataclasses import dataclass, field
from decimal import Decimal, InvalidOperation

import numpy as np

from bootstrap import configure_runtime

configure_runtime()

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition
from maa.pipeline import JOCR

from common import ControllerSessions, param_dict
from maa_ops import android_back, box_center, capture_frame, click_point, find_match
from training_digits import CUTOFFS, read_stocks, save_item_sample, save_stock_sample, stock_row, white_masks


PREFIX = "__DailyTraining"
CENTERS = (188, 302, 417, 532)
ENERGY_ROI = (550, 60, 128, 46)
PROGRESS_ROI = (600, 372, 95, 32)  # White progress line below the gold bonus.
SCENE_POINT = (75, 450)  # Observed input outside the purchase/energy modal.
MAX_BATCH = 10
ENERGY_RESERVE = 1
FINISH_OVERFLOW_LIMIT = 100
INPUT_INTERVAL = 0.06
RESPONSE_TIMEOUT = 5.0
PARTIAL_RECHECK_SECONDS = 6.0
MAX_RESPONSE_SECONDS = 12.0
RETRYABLE_READ_STOP = "连续六次无法明确读取调教数字，停止消耗"
ROOM_FINISH_WAIT = 4.5
STORY_FOLLOWUP_WAIT = 2.0
BONUS_FILTER_WAIT = 3.0
FALLBACK_LIMIT = 5
GROUP_BUTTON_ROIS = (
    (118, 495, 56, 58), (252, 495, 56, 58), (385, 495, 56, 58), (519, 495, 56, 58),
    (118, 576, 56, 58), (252, 576, 56, 58), (385, 576, 56, 58),
)
VISIT_HIT_LIMITS = (
    "OpenFromMain", "OpenBonusFilter", "SetBonusOn", "SetBonusOff", "ScrollToBonus",
    "ScrollToProgressBottom", "AdvanceProgress", "ApplyNotMax", "ReopenEmptyBonus", "OpenFilter",
    "CycleProgressFilter", "SwipeFilterToProgress", "EnterNextRoom", "CloseEnergyPrompt", "CloseShortagePopup",
    "ReturnRoomListFromDetailFallback", "ReturnRoomListFromDetail", "ReturnMainFromRoomList", "SelectCommonTab",
    "SelectEventTab", "CloseFilterAfterFailure", "CloseStoryPrompt", "CloseLimitPrompt", "FinishedReturn",
    "OpenGroupFilter", "ResetBeforeGroup", "HideUnmarked", "SelectGroup",
    "ReopenEmptyGroup", "ResetEmptyGroup", "OpenGroupCleanup", "ResetAfterGroup", "ReturnFromEmptyFallback",
)
TIER_VALUES = {3: (500, 600), 2: (200, 240), 1: (100, 120)}
NUMBER_TOKEN = re.compile(r"(?<![0-9])(?:[0-9]{1,3}(?:,[0-9]{3})+|[0-9]+)(?![0-9])")
PERCENT_TOKEN = re.compile(r"(?<![0-9.])(\d+(?:\.\d{1,2})?)\s*%(?![0-9])")
FRACTION_TOKEN = re.compile(r"(?<!\d)(\d+)\s*/\s*(\d+)(?!\d)")


@dataclass
class TrainingSession:
    mode: str
    limit: int | None
    tabs: tuple[str, str]
    regular_fallback: bool = True
    prefer_tier_three: bool = False
    group: int = 0
    group_filter_active: bool = False
    settlement_abandoned: bool = False
    bonus_filter_clicked_at: float | None = None
    bonus_label_seen: bool = False
    confirmed: int = 0
    issued: int = 0
    pending: dict | None = None
    stop: str = ""
    goal_met: bool = False
    energy_reserve_reached: bool = False
    room: int = 3
    capacity: tuple[int, int] | None = None
    no_items: bool = False
    no_target: bool = False
    empty_tiers: dict[str, set[int | None]] = field(default_factory=dict)
    empty_tabs: set[str] = field(default_factory=set)
    unresolved_tabs: dict[str, str] = field(default_factory=dict)
    item_tier: int | None = None
    tier_has_stock_that_would_overflow: bool = False
    item_read_failures: int = 0
    selection: tuple | None = None
    selection_tries: int = 0
    selection_probe: tuple | None = None
    zero_batches: int = 0
    finish_probe_until: float = 0.0
    finish_deadline: float | None = None
    story_declined: bool = False
    reenter: bool = False
    last_completed_at_confirmed: int | None = None
    finishing_item_used: bool = False
    read_failures: int = 0
    last_log: str = ""

    @property
    def can_finish_on_main(self) -> bool:
        # An empty visit ends this task, not the account. Never settle a batch by skipping it.
        return self.pending is None and (
            self.goal_met or self.energy_reserve_reached or self.no_items or self.no_target or self.mode == "fallback"
        )


_SESSIONS = ControllerSessions[TrainingSession]()


def _session(context):
    return _SESSIONS.require(context)


def _param(raw):
    return param_dict(raw) or {}


def _log(session, message):
    if message != session.last_log:
        print(f"[调教] {message}", flush=True)
        session.last_log = message


def _use_priority_fallback(session, reason):
    if session.regular_fallback or session.mode == "fallback" or session.issued:
        return
    session.mode = "fallback"
    session.limit = FALLBACK_LIMIT
    session.tabs = ("common",)
    session.item_tier = 1
    _log(session, f"{reason}。本轮计划调整为使用通用栏最低级素材（100／120分）调教{FALLBACK_LIMIT}次。")


def _find(context, image, suffix, roi=None):
    return find_match(context, image, PREFIX + suffix, roi, strict=True)


def _click(context, point):
    if not click_point(context, point):
        raise RuntimeError(f"输入未确认：{point}")


def _center(box):
    point = box_center(box)
    if point is None:
        raise ValueError("识别框为空")
    return point


def _ocr(context, image, roi):
    detail = context.run_recognition_direct("OCR", JOCR(roi=tuple(roi), only_rec=False), image)
    if detail is None:
        raise RuntimeError("数字OCR未能启动")
    return [(str(r.text), tuple(map(int, r.box))) for r in detail.all_results if getattr(r, "text", "")]


def _integer(text):
    normalized = re.sub(r"\s+", "", text).replace("，", ",")
    matches = list(NUMBER_TOKEN.finditer(normalized))
    return int(matches[0].group().replace(",", "")) if len(matches) == 1 else None


def _percent(text):
    normalized = re.sub(r"\s+", "", text).replace("％", "%")
    matches = list(PERCENT_TOKEN.finditer(normalized))
    if len(matches) != 1:
        return None
    try:
        value = Decimal(matches[0][1]) * 100
        return int(value) if value == int(value) and 0 <= value <= 10000 else None
    except (InvalidOperation, ValueError):
        return None


def _fraction(text):
    normalized = re.sub(r"\s+", "", text)
    matches = list(FRACTION_TOKEN.finditer(normalized))
    if len(matches) != 1:
        return None
    current, total = map(int, matches[0].groups())
    return (current, total) if 0 <= current <= 5000 and total > 0 else None


def _page(context, image):
    if _find(context, image, "PromptTitle"):
        return None
    common = _find(context, image, "CommonSelected")
    event = _find(context, image, "EventSelected")
    if bool(common) == bool(event):
        return None
    # The title is translucent over the animated character. The selected tab
    # has a stable plate and is also the anchor for the item rows below it.
    selected = common if common else event
    return ("common" if common else "event"), int(selected.box[1]) - 950


def _isolated_stock_matches(context, row, stock, diagnostics):
    """Require a separate, right-aligned digit run for every digit, including the first."""
    low = row.min(axis=2)
    white = (low >= 175) & (row.max(axis=2) - low <= 20)
    edges = np.diff(np.pad(white.any(axis=0).astype(np.int8), 1))
    spans = list(zip(np.flatnonzero(edges == 1), np.flatnonzero(edges == -1)))
    digits = str(stock)
    if len(spans) < len(digits):
        return False
    runs = spans[-len(digits):]
    left, right = runs[0][0], runs[-1][1]
    # A short gap or another full-height glyph on the left may be a missed leading digit.
    if right < row.shape[1] - 8 or left < 5 or white[:, left - 5:left].any():
        return False
    for start, end in spans[:-len(digits)]:
        if white[:, start:end].any(axis=1).sum() >= 10:
            return False
    for i, (start, end) in enumerate(runs):
        if not 4 <= end - start <= 13 or not 11 <= white[:, start:end].any(axis=1).sum() <= 18:
            return False
        if i and start - runs[i - 1][1] > 5:
            return False
    # Retain stroke brightness without the adjacent icon or colored background.
    ink = np.where(white[:, left:right], low[:, left:right], 0).astype(np.uint8)
    view = np.repeat(np.repeat(np.pad(ink, 4), 2, axis=0), 2, axis=1)
    result = context.run_recognition_direct(
        "OCR", JOCR(only_rec=True, threshold=0.95), np.repeat(view[:, :, None], 3, axis=2)
    )
    diagnostics["独立数字行"] = [(r.text, round(r.score, 4)) for r in result.all_results] if result else []
    return bool(
        result and result.hit and len(result.filtered_results) == 1
        and result.filtered_results[0].text.strip() == digits
    )


def _read_stock_fallback(context, row, diagnostics):
    # An empty or low-confidence first pass must not suppress the second reading.
    readings = []
    observed = set()
    evidence = diagnostics["两档补读"]
    for cutoff, mask in zip(CUTOFFS, white_masks(row)):
        spans = diagnostics.get("逐位", {}).get(cutoff, {}).get("范围")
        if spans:
            mask = mask[:, spans[0][0]:spans[-1][1]]
        elif not mask.any() or mask[:, 0].any() or mask[:, -1].any():
            evidence[cutoff] = "白字为空或触边"
            continue
        padded = np.pad(mask.astype(np.uint8) * 255, 5)
        view = np.repeat(padded[:, :, None], 3, axis=2)
        result = context.run_recognition_direct("OCR", JOCR(only_rec=True, threshold=0.9), view)
        if result is None:
            evidence[cutoff] = "OCR 无结果"
            continue
        evidence[cutoff] = [(r.text, round(r.score, 4)) for r in result.all_results]
        observed.update(_integer(r.text) for r in result.all_results)
        if result.hit and len(result.filtered_results) == 1:
            value = _integer(result.filtered_results[0].text)
            if value is not None:
                readings.append(value)
    if len(readings) == 2 and readings[0] == readings[1]:
        return readings[0]
    # Require two independent corroborations for a single usable mask.
    if len(readings) == 1 and diagnostics["解析候选"] == readings and observed <= {None, readings[0]}:
        if _isolated_stock_matches(context, row, readings[0], diagnostics):
            return readings[0]
    return None


def _event_tier_three(tab, value):
    return tab == "event" and value in TIER_VALUES[3]


def _stock_summary(item):
    ocr = item["stock_ocr"]
    templates = [detail.get("结果") for detail in ocr.get("逐位", {}).values()]
    isolated = f"，独立数字行{ocr['独立数字行']}" if "独立数字行" in ocr else ""
    return (
        f"第{item['index'] + 1}格（加成{item['value'] or '未知'}，整栏{ocr['解析候选']}，"
        f"逐位{templates}，补读{ocr['两档补读']}{isolated}）"
    )


def _resolve_stock(context, image, x, shift, item, tab, matched=None):
    diagnostics = item["stock_ocr"]
    counts = diagnostics["解析候选"]
    row = stock_row(image, x, shift)
    if row is None or diagnostics.get("无限") or diagnostics.get("模板冲突"):
        return None
    if matched is not None and (not counts or counts == [matched]):
        diagnostics["来源"] = "逐位模板"
        return matched
    stock = _read_stock_fallback(context, row, diagnostics)
    if stock is None:
        return None
    # Don't let OCR overwrite even one complete, conflicting template reading.
    for detail in diagnostics.get("逐位", {}).values():
        text = detail.get("结果")
        if (text and int(text.replace(",", "")) != stock) or detail.get("位数", len(str(stock))) != len(str(stock)):
            diagnostics["模板冲突"] = True
            return None
    diagnostics["来源"] = "模板与局部OCR" if matched is not None else "局部OCR复核"
    if not counts or stock in counts:
        return stock
    if not _event_tier_three(tab, item["value"]) or len(counts) != 1:
        return None
    # An OCR box may miss the last digit (e.g. 72 instead of 724).
    if str(stock).startswith(str(counts[0])):
        right = diagnostics["数字框右界"]
        tail = row[:, max(0, right + 2 - (x - 42)):]
        if tail.size and np.count_nonzero(white_masks(tail)[-1]) >= 5:
            diagnostics["整栏漏尾"] = True
            return stock
    if _isolated_stock_matches(context, row, stock, diagnostics):
        return stock
    return None


def _record_stock_failure(session, image, shift, tab, item):
    index = item["index"]
    row = stock_row(image, CENTERS[index], shift)
    if row is None:
        return
    try:
        path = save_stock_sample(row, tab, index)
    except OSError as error:
        path = f"保存失败 {error}"
    _log(session, f"库存取样 {path}，识别详情 {item['stock_ocr']!r}。")


def _selection_mark(context, image, x, shift):
    # The two cyan pointers sit outside the item rim. Restrict the template to
    # the left pointer: blue item art and the opposite corner are not anchors.
    top = 1060 + shift
    corner = bool(_find(context, image, "SelectedCorner", (x - 54, top, 32, 34)))
    b, g, r = np.moveaxis(image[top:top + 30, x - 52:x + 52, :3].astype(np.int16), -1, 0)
    cyan = (b >= 155) & (g >= 140) & (b - r >= 43) & (g - r >= 32) & (np.abs(b - g) <= 38)
    left = np.count_nonzero(cyan[8:27, 2:21])
    right = np.count_nonzero(cyan[8:27, 83:102])
    # The selected halo is above the normal blue rim. Require a broad, thin
    # arc rather than a single bright patch in the animated background.
    arc = np.count_nonzero(cyan[:12, 31:73].any(axis=0))
    paired = left >= 20 and right >= 20
    if corner and (paired or arc >= 25):
        return "template"
    if paired and arc >= 25:
        return "halo"
    return None


def _snapshot(context, image, tab, shift, session: TrainingSession):
    energy_texts = [text for text, _ in _ocr(context, image, ENERGY_ROI)]
    progress_texts = [text for text, _ in _ocr(context, image, PROGRESS_ROI)]
    energy_matches = []
    for text in energy_texts:
        match = _fraction(text)
        if match is not None:
            energy_matches.append(match[0])
    percentages = []
    for text in progress_texts:
        if "+" in text or "＋" in text:
            continue
        value = _percent(text)
        if value is not None:
            percentages.append(value)
    if len(energy_matches) != 1 or len(percentages) != 1:
        _log(session, f"无法唯一确认点数或进度，点数 OCR {energy_texts!r}，进度 OCR {progress_texts!r}。")
        return None
    rows = _ocr(context, image, (130, 1008 + shift, 450, 162))
    items = []
    slots = []
    for index, x in enumerate(CENTERS):
        data = {"index": index, "value": None, "percent": None, "count": None, "selected": False}
        values, percents, counts = [], [], []
        stock_ocr = {"整栏文字与位置": [], "解析候选": counts, "两档补读": {}}
        data["stock_ocr"] = stock_ocr
        # During settlement only the original slot can verify the pending input.
        if session.pending and (tab != session.pending["tab"] or index != session.pending["index"]):
            items.append(data)
            continue
        for text, box in rows:
            cx, cy = _center(box)
            if abs(cx - x) > 54:
                continue
            normalized = re.sub(r"\s+", "", text).replace("，", ",")
            if 1005 + shift <= cy < 1033 + shift:
                value = _percent(normalized)
                if value is not None:
                    percents.append(value)
            elif 1033 + shift <= cy < 1070 + shift:
                value = _integer(normalized)
                if value is not None and 0 < value <= 100000:
                    values.append(value)
            elif 1122 + shift <= cy <= 1165 + shift and cx >= x + 8:
                stock_ocr["整栏文字与位置"].append((text, box))
                value = _integer(normalized)
                if value is not None:
                    counts.append(value)
                    stock_ocr["数字框右界"] = box[0] + box[2]
        for name, candidates in (("value", values), ("percent", percents), ("count", counts)):
            if len(candidates) == 1:
                data[name] = candidates[0]
        if not session.pending:
            data["selected"] = _selection_mark(context, image, x, shift)
        # Legacy allow-rare preferences never override this hard prohibition.
        data["forbidden"] = (
            (tab == "common" and index == 3)
            or (data["value"] is not None and data["value"] >= 2000)
            or bool(_find(context, image, "ForbiddenFruit", (x - 54, 1070 + shift, 108, 98)))
        )
        # An unfilled event slot has a plus sign, not a zero inventory label.
        data["vacant"] = (
            not session.pending and tab == "event" and not data["forbidden"]
            and data["value"] is None and data["percent"] is None and data["count"] is None
            and bool(_find(context, image, "VacantItem", (x - 30, 1088 + shift, 60, 60)))
        )
        if not data["forbidden"] and data["value"] is not None:
            slots.append((index, x, stock_ocr))
        items.append(data)
    matched = read_stocks(context, image, shift, slots)
    for index, x, _ in slots:
        item = items[index]
        item["count"] = _resolve_stock(context, image, x, shift, item, tab, matched.get(index))
    return {
        "tab": tab, "energy": energy_matches[0], "progress": percentages[0], "items": items, "rows": rows,
        "energy_ocr": energy_texts, "progress_ocr": progress_texts,
    }


def _capacity(snapshot, previous=None):
    """Keep all integer limits consistent with rounded item percentages.

    b-.5 <= 10000*value/limit < b+.5. A plausible round-number estimate
    must never authorize an additional resource input.
    """
    low, high = previous or (1, 10000000)
    evidence = 0
    for item in snapshot["items"]:
        value, bps = item["value"], item["percent"]
        if value is None or bps is None or bps <= 0:
            continue
        low = max(low, 20000 * value // (2 * bps + 1) + 1)
        high = min(high, 20000 * value // (2 * bps - 1))
        evidence += 1
    return (low, high) if evidence and low <= high else None


def _estimate(bounds):
    low, high = bounds
    for step in (100000, 10000, 1000, 100, 10, 1):
        first, last = math.ceil(low / step), high // step
        if first == last:
            return first * step
    return (low + high) // 2


def _safe_remaining(progress, bounds):
    if progress >= 10000:
        return 0
    # Worst case of largest current integer and smallest possible room limit.
    return max(0, (19999 - 2 * progress) * bounds[0] // 20000 + 1)


def _remaining_range(progress, bounds):
    if progress >= 10000:
        return 0, 0
    # The lower edge of the displayed percentage gives the largest possible gap.
    high = min(bounds[1], (20001 - 2 * progress) * bounds[1] // 20000)
    return _safe_remaining(progress, bounds), high


def _remaining_text(progress, bounds, planned=0):
    low, high = _remaining_range(progress, bounds)
    if high <= planned:
        return "调教完成"
    low, high = max(0, low - planned), high - planned
    points = str(low) if low == high else f"{low}–{high}"
    return f"离调教完成还差{points}点"


class SettlementError(RuntimeError):
    """An unresolved input batch may not be replayed by navigation recovery."""


def _settlement_deadline(session):
    pending = session.pending
    return max(pending["time"] + RESPONSE_TIMEOUT, pending.get("recheck_until", 0), session.finish_deadline or 0)


def _settlement_error(session, snapshot, reason):
    pending = session.pending
    tab = "通用" if pending["tab"] == "common" else "活动"
    message = (
        f"批次核对失败（{reason}）。第{session.room}房{tab}第{pending['index'] + 1}格，"
        f"计划{pending['planned']}次，已发送{pending['sent']}次，已等待{time.monotonic() - pending['time']:.2f}秒。"
        f"批前库存{pending['stock']}、点数{pending['energy']}、进度{pending['progress'] / 100:.2f}%，"
        f"库存识别 {pending['stock_ocr']!r}，点数 OCR {pending['energy_ocr']!r}，进度 OCR {pending['progress_ocr']!r}。"
    )
    if snapshot is not None:
        item = snapshot["items"][pending["index"]]
        after_tab = "通用" if snapshot["tab"] == "common" else "活动"
        observed = pending["stock"] - item["count"] if item["count"] is not None else "未知"
        message += (
            f"批后{after_tab}栏同格加成{item['value']}、库存{item['count']}（差值{observed}）、"
            f"点数{snapshot['energy']}、进度{snapshot['progress'] / 100:.2f}%，"
            f"库存识别 {item['stock_ocr']!r}，点数 OCR {snapshot['energy_ocr']!r}，"
            f"进度 OCR {snapshot['progress_ocr']!r}。"
        )
    _log(session, message)
    return SettlementError(reason)


def _settle(session, snapshot, *, frame_time=None):
    pending = session.pending
    item = snapshot["items"][pending["index"]]
    now = time.monotonic()
    if frame_time is None:
        frame_time = now
    deadline = _settlement_deadline(session)
    same_item = snapshot["tab"] == pending["tab"] and item["value"] == pending["value"]
    consumed = pending["stock"] - item["count"] if same_item and item["count"] is not None else None
    if consumed is None or not 0 <= consumed <= pending["sent"]:
        pending.pop("last_count", None)
    # Near the cap, infinity can replace the stock even before the progress display updates.
    can_finish = pending["sent"] * pending["value"] >= _safe_remaining(pending["progress"], pending["capacity"])
    closing = snapshot["progress"] < pending["progress"] or snapshot["progress"] == 10000
    if can_finish and (closing or (consumed is not None and consumed > pending["sent"])):
        pending.pop("last_count", None)
        if now >= deadline:
            raise _settlement_error(session, snapshot, "收尾后未确认自由调教模式，保留末批账目")
        return
    if consumed is None:
        if now >= deadline:
            raise _settlement_error(session, snapshot, "连点后道具或库存无法确认，保留未结清账目，停止消耗")
        return
    elapsed = frame_time - pending["time"]
    if not 0 <= consumed <= pending["sent"]:
        if _event_tier_three(pending["tab"], pending["value"]) and now < deadline:
            _log(session, "活动三级道具库存变化超出本批发送次数，等待重新识别，不补点。")
            return
        raise _settlement_error(session, snapshot, "库存变化超出本批发送次数，停止消耗")
    observed = snapshot["progress"] - pending["progress"]
    low, high = pending["capacity"]
    gain = consumed * pending["value"] * 10000
    # Two rounded progress observations can differ by one basis point.
    max_gain = (observed + 1) * high
    if consumed and pending["finish_overflow"] and snapshot["progress"] >= 10000:
        # At 100%, the room can clamp the credited gain below the item's value.
        max_gain += pending["finish_overflow"] * 10000
    if gain < (observed - 1) * low or gain > max_gain:
        pending.pop("last_count", None)
        if now >= deadline:
            raise _settlement_error(session, snapshot, "库存减少与进度增长不一致，保留本批账目，不盲目补点")
        return
    if snapshot["energy"] < pending["energy"] - consumed:
        raise _settlement_error(session, snapshot, "调教点减少超过已核实道具数，停止消耗")
    complete = consumed == pending["sent"]
    # OCR itself can use up the initial response window. Give a plausible partial
    # result one bounded second look, never a rolling timeout on each new frame.
    if 0 < consumed < pending["sent"] and "recheck_until" not in pending:
        pending["recheck_until"] = min(now + PARTIAL_RECHECK_SECONDS, pending["time"] + MAX_RESPONSE_SECONDS)
        deadline = _settlement_deadline(session)
        if now < deadline:
            _log(session, f"本批已发送{pending['sent']}次，初读消耗{consumed}次，原格复核中，暂不补点。")
    if pending.get("last_count") != consumed:
        pending["last_count"] = consumed
        pending["stable_since"] = frame_time
        pending["observations"] = 1
    else:
        pending["observations"] += 1
    if not complete:
        # The recheck window limits further polling. Evaluate the current frame
        # before timing out, but never accept a late zero or exceed the batch cap.
        stable = elapsed >= 0.8 and pending["observations"] >= 2 and frame_time - pending["stable_since"] >= 0.3
        if now >= pending["time"] + MAX_RESPONSE_SECONDS:
            raise _settlement_error(session, snapshot, "本批复核达到总时限，不再补点")
        if now >= deadline and (not stable or consumed == 0):
            raise _settlement_error(session, snapshot, "本批响应未能稳定，不再补点")
        if not stable:
            return
    session.confirmed += consumed
    if consumed and consumed * pending["value"] >= _safe_remaining(pending["progress"], pending["capacity"]):
        session.finish_probe_until = pending["time"] + ROOM_FINISH_WAIT
    if consumed and pending["finish_overflow"]:
        session.finishing_item_used = True
    session.zero_batches = session.zero_batches + 1 if consumed == 0 else 0
    session.pending = None
    _log(
        session,
        f"核对本批：发出{pending['sent']}次，库存{pending['stock']}→{item['count']}，实际使用{consumed}个，"
        f"点数{pending['energy']}→{snapshot['energy']}，进度{pending['progress'] / 100:.2f}%→{snapshot['progress'] / 100:.2f}%；"
        f"{_remaining_text(snapshot['progress'], pending['capacity'])}；"
        f"漏点{pending['sent'] - consumed}次，本轮已确认{session.confirmed}次。",
    )
    if session.zero_batches >= 3:
        session.stop = "连续三批没有实际消耗，停止补点"


def _stop_at_budget(session, energy):
    if session.limit is not None and session.confirmed >= session.limit:
        session.goal_met = True
        session.stop = f"已确认使用{session.confirmed}次，达到本轮{session.limit}次额度"
    elif energy == ENERGY_RESERVE:
        session.energy_reserve_reached = True
        session.stop = f"已保留最后{ENERGY_RESERVE}点调教点，停止消耗"
    elif energy == 0:
        session.energy_reserve_reached = True
        session.stop = "调教点已为0，无可继续使用的点数"
    return bool(session.stop)


def _finish_room(session, energy):
    # Reaching free mode proves the cap was reachable within the sent clicks.
    # Intersect that bound with the range from the rounded pre-batch progress.
    if session.pending:
        pending = session.pending
        low, high = _remaining_range(pending["progress"], pending["capacity"])
        value = pending["value"]
        minimum = (low + value - 1) // value
        maximum = min((high + value - 1) // value, pending["sent"])
        if not (1 <= minimum == maximum):
            session.stop = str(_settlement_error(session, None, "房间完成后隐藏库存，无法唯一确认最后一批消耗"))
            session.settlement_abandoned = True
            _log(session, session.stop)
            return
        session.confirmed += minimum
        session.pending = None
        _log(
            session,
            f"已识别自由调教模式，批前缺口{low}–{high}分，道具+{value}分，"
            f"本批发送{pending['sent']}次，确认消耗{minimum}次。",
        )
    if not _stop_at_budget(session, energy):
        if session.last_completed_at_confirmed == session.confirmed:
            session.no_target = True
            session.stop = "重新筛选后仍进入已满房间，未找到新的可调教对象"
        else:
            session.last_completed_at_confirmed = session.confirmed
            session.reenter = True
    budget = "尚未读取初始点数" if session.limit is None else f"本轮确认{session.confirmed}/{session.limit}次"
    outcome = "返回主页，重新筛选可调教角色" if session.reenter else session.stop
    _log(session, f"第{session.room}房已满，{budget}。{outcome}。")


def _empty_tiers(items):
    """Only cache negative evidence. None denotes the whole usable tab."""
    if any(item["value"] is None and item["count"] != 0 for item in items):
        return set()
    empty = {
        tier for tier, values in TIER_VALUES.items()
        if all(item["count"] == 0 for item in items if item["value"] in values)
    }
    if all(item["count"] == 0 for item in items):
        empty.add(None)
    return empty


def _preferred_tab(session):
    return next((
        name for name in session.tabs
        if name not in session.empty_tabs and name not in session.unresolved_tabs
        and session.item_tier not in session.empty_tiers.get(name, ())
    ), None)


def _advance_tier(session):
    tier = session.item_tier
    if session.mode == "fallback":
        session.stop = "通用栏没有库存足够且不会溢出的最低级素材"
    elif session.unresolved_tabs:
        details = "、".join(session.unresolved_tabs.values())
        session.stop = f"没有可安全使用的{tier}级道具，仍有库存未确认，停止调教。{details}"
    elif session.tier_has_stock_that_would_overflow:
        session.stop = f"{tier}级道具仍有库存，剩余进度无法安全容纳，停止调教"
    elif all(None in session.empty_tiers.get(name, ()) for name in session.tabs):
        session.no_items = True
        session.stop = "无调教道具：通用、活动两栏可用道具均已耗尽，返回主页继续下一项"
    elif tier in (3, 2) and all(tier in session.empty_tiers.get(name, ()) for name in session.tabs):
        session.item_tier = tier - 1
        session.empty_tabs.clear()
        session.selection_probe = None
        session.item_read_failures = 0
        low, high = TIER_VALUES[tier - 1]
        _log(session, f"两栏{tier}级道具已用完，改用{low}／{high}分的{tier - 1}级道具。")
        return
    else:
        session.stop = "允许的两栏均无可明确使用且不会溢出的道具"
    _log(session, session.stop)


def _step(context, image, session):
    # Measure stability between fresh screenshots, excluding variable OCR time.
    frame_time = time.monotonic()
    page = _page(context, image)
    if page is None:
        session.selection_probe = None
        if session.pending:
            session.pending.pop("last_count", None)
            if time.monotonic() >= _settlement_deadline(session):
                raise _settlement_error(session, None, "连点后无法确认原道具栏，停止消耗")
        return
    if _find(context, image, "FreeMode"):
        _finish_room(session, None)
        return
    tab, shift = page
    snapshot = _snapshot(context, image, tab, shift, session)
    if snapshot is not None and snapshot["progress"] >= 10000 and session.finish_deadline is None:
        session.finish_deadline = time.monotonic() + ROOM_FINISH_WAIT
        _log(session, "房间进度已达100%，等待结束动画与剧情邀请。")
    if snapshot is None:
        session.selection_probe = None
        session.read_failures += 1
        if session.pending:
            session.pending.pop("last_count", None)
            if time.monotonic() >= _settlement_deadline(session):
                raise _settlement_error(session, None, "连点后无法读取点数或进度，保留账目并停止")
            return
        if time.monotonic() < max(session.finish_probe_until, session.finish_deadline or 0):
            return
        if session.read_failures >= 6:
            raise RuntimeError(RETRYABLE_READ_STOP)
        return
    session.read_failures = 0
    if session.pending:
        try:
            _settle(session, snapshot, frame_time=frame_time)
        except SettlementError:
            if session.pending and tab == session.pending["tab"]:
                _record_stock_failure(session, image, shift, tab, snapshot["items"][session.pending["index"]])
            raise
        return
    if session.stop or session.reenter:
        return
    if session.limit is None:
        energy = snapshot["energy"]
        session.limit = max(0, energy - ENERGY_RESERVE)
        _log(session, f"首次读到{energy}点。按保留{ENERGY_RESERVE}点计算，本轮计划调教{session.limit}次。")
    if session.finish_deadline is not None:
        if time.monotonic() >= session.finish_deadline:
            if snapshot["progress"] >= 10000 and not session.story_declined:
                _finish_room(session, snapshot["energy"])
            else:
                session.stop = "剧情邀请后的房间状态无法确认，停止消耗"
                _log(session, session.stop)
        return
    if time.monotonic() < session.finish_probe_until:
        return
    if _stop_at_budget(session, snapshot["energy"]):
        _log(session, f"{session.stop}；当前剩余调教点{snapshot['energy']}，房间进度{snapshot['progress'] / 100:.2f}%。")
        return
    items = [
        item for item in snapshot["items"]
        if not item["forbidden"] and not item.get("vacant")
        and (session.mode != "fallback" or (tab == "common" and item["index"] == 0))
    ]
    # This is a complete, non-settlement frame. Cache neither the usable count
    # nor the selected slot: both must come from the current screen before input.
    session.empty_tiers[tab] = _empty_tiers(items)
    preferred = _preferred_tab(session)
    if preferred is None:
        _advance_tier(session)
        return
    if tab != preferred:
        session.selection_probe = None
        result = _find(context, image, "CommonTab" if preferred == "common" else "EventTab")
        if result:
            _log(session, f"切换到{'通用' if preferred == 'common' else '活动'}栏检查可用道具。")
            _click(context, _center(result.box))
        return
    tier_values = TIER_VALUES.get(session.item_tier)
    stocked = [
        item for item in items
        if item["value"] and item["count"] is not None and item["count"] > 0
        and (tier_values is None or item["value"] in tier_values)
    ]
    bounds = session.capacity
    if stocked:
        bounds = _capacity(snapshot, bounds)
        if bounds is None:
            session.stop = "无法用实际加成和百分比约束房间上限，停止消耗"
            _log(session, session.stop)
            return
        session.capacity = bounds
    remaining, max_remaining = _remaining_range(snapshot["progress"], bounds) if bounds is not None else (0, 0)
    eligible = [item for item in stocked if item["value"] <= remaining]
    item_limit = remaining if session.finishing_item_used else min(max_remaining, remaining + FINISH_OVERFLOW_LIMIT)
    if not eligible and item_limit > remaining:
        # A single finishing item may fit exactly within the rounded display's uncertainty.
        eligible = [item for item in stocked if remaining < item["value"] <= item_limit]
    if tier_values is not None:
        uncertain = [
            item for item in items
            if (item["value"] in tier_values and item["count"] is None)
            or (item["value"] is None and item["count"] != 0)
        ]
        # An unreadable event stock is neither zero nor usable. It must not block
        # a verified peer, authorize a tier change, or mask an unknown score.
        if uncertain:
            tab_label = "通用" if tab == "common" else "活动"
            slots = "、".join(_stock_summary(item) for item in uncertain)
            known_event_scores = all(_event_tier_three(tab, item["value"]) for item in uncertain)
            if eligible and known_event_scores:
                _log(session, f"跳过库存不明的{tab_label}栏{slots}，仅使用同栏库存已确认的三级道具。")
            else:
                session.item_read_failures += 1
                cannot_fit = known_event_scores and bounds is not None and all(
                    item["value"] > item_limit for item in uncertain
                )
                if session.item_read_failures >= 6 and not cannot_fit:
                    for unresolved in uncertain:
                        _record_stock_failure(session, image, shift, tab, unresolved)
                if known_event_scores and (cannot_fit or session.item_read_failures >= 6):
                    session.unresolved_tabs[tab] = f"{tab_label}栏{slots}"
                    session.item_read_failures = 0
                    reason = _remaining_text(snapshot["progress"], bounds) if cannot_fit else "库存复读仍有冲突"
                    _log(session, f"{reason}，暂不使用{tab_label}栏{slots}，继续检查同级道具。")
                elif session.item_read_failures >= 6:
                    session.stop = f"无法确认{session.item_tier}级道具的分数或库存，停止调教"
                    _log(session, f"{session.stop}。{tab_label}栏{slots}")
                return
        session.item_read_failures = 0
    if not eligible:
        if tier_values is None:
            for unresolved in items:
                if unresolved["count"] is None and unresolved["value"] is not None and unresolved["value"] <= item_limit:
                    _record_stock_failure(session, image, shift, tab, unresolved)
        session.empty_tabs.add(tab)
        if session.item_tier is not None and stocked:
            session.tier_has_stock_that_would_overflow = True
        tab_label = "通用" if tab == "common" else "活动"
        tier_label = f"{session.item_tier}级" if session.item_tier is not None else ""
        if session.mode != "fallback":
            _log(session, f"{tab_label}栏无安全可用的{tier_label}道具。")
        return
    item = min(eligible, key=lambda data: (data["value"], data["index"]))
    selected = [data["index"] for data in snapshot["items"] if data["selected"]]
    selection = (tab, item["index"])
    # A three-part halo can survive a template miss on a different background.
    # Confirm that fallback on a fresh frame before authorizing resource input.
    if selected == [item["index"]] and item["selected"] == "halo":
        if session.selection_probe != selection:
            session.selection_probe = selection
            return
    else:
        session.selection_probe = None
    if selected != [item["index"]]:
        if selection != session.selection:
            session.selection, session.selection_tries = selection, 0
        target = f"{'通用' if tab == 'common' else '活动'}第{item['index'] + 1}格（+{item['value']}）"
        seen = "、".join(f"第{i + 1}格" for i in selected) or "无"
        if session.selection_tries >= 3:
            session.stop = f"三次选择{target}后仍无法唯一确认选中标记（识别到：{seen}），停止消耗"
            try:
                strip = image[1008 + shift:1170 + shift, 130:590, :3]
                path = save_item_sample(strip, tab, item["index"], "Selection")
                _log(session, f"{session.stop}。道具栏取样：{path}")
            except OSError as error:
                _log(session, f"{session.stop}。道具栏取样失败：{error}")
            return
        session.selection_tries += 1
        _log(session, f"选择{target}，当前选中：{seen}，第{session.selection_tries}/3次。")
        point = (CENTERS[item["index"]], 1120 + shift)
        if session.selection_tries == 1:
            _click(context, point)
        elif not click_point(context, point, hold_ms=150):
            raise RuntimeError(f"选物输入未确认：{point}")
        return
    session.selection_probe = None
    session.selection_tries = 0
    if "独立数字行" in item["stock_ocr"]:
        _log(session, f"{_stock_summary(item)}，按数字轮廓与独立复读确认库存{item['count']}。")
    finish_overflow = max(0, item["value"] - remaining)
    room_count = 1 if finish_overflow else remaining // item["value"]
    spendable_energy = snapshot["energy"] - ENERGY_RESERVE
    count = min(MAX_BATCH, session.limit - session.confirmed, spendable_energy, item["count"], room_count)
    # A stable, reconciled partial batch can be retried for the remaining quota.
    max_issued = 3 * session.limit if session.mode == "fallback" else 3 * session.limit + 30
    count = min(count, max_issued - session.issued) if session.mode == "fallback" else count
    if count <= 0 or session.issued + count > max_issued:
        session.stop = "达到安全点击边界，停止消耗"
        _log(session, session.stop)
        return
    pending = {
        "tab": tab, "index": item["index"], "value": item["value"], "stock": item["count"],
        "energy": snapshot["energy"], "progress": snapshot["progress"], "capacity": bounds,
        "time": time.monotonic(), "sent": 0, "planned": count, "finish_overflow": finish_overflow,
        "stock_ocr": item["stock_ocr"], "energy_ocr": snapshot["energy_ocr"], "progress_ocr": snapshot["progress_ocr"],
    }
    session.pending = pending
    gain = count * item["value"]
    item_label = f"{'通用' if tab == 'common' else '活动'}第{item['index'] + 1}格道具"
    after = _remaining_text(snapshot["progress"], bounds, gain)
    if finish_overflow:
        _log(
            session,
            f"收尾缺口估计{remaining}–{max_remaining}点，道具+{item['value']}点。"
            f"按百分比舍入容差放行1次，最多溢出{finish_overflow}点，点击后核对实际消耗和进度。",
        )
    _log(
        session,
        f"第{session.room}房计划用{count}个{item_label}（单个+{item['value']}，合计+{gain}点）。"
        f"按计划用完后{after}。当前进度{snapshot['progress'] / 100:.2f}%，"
        f"上限估计{_estimate(bounds)}（整数范围{bounds[0]}–{bounds[1]}），"
        f"库存{item['count']}（{item['stock_ocr']['来源']}），调教点{snapshot['energy']}。",
    )
    # One bounded resource-input batch, never a page-navigation loop. This point
    # stays outside observed modal controls if a prompt arrives during the batch.
    for index in range(count):
        if context.tasker.stopping:
            break
        pending["sent"] += 1
        session.issued += 1
        _click(context, SCENE_POINT)
        if index + 1 < count:
            time.sleep(INPUT_INTERVAL)
    pending["time"] = time.monotonic()


@AgentServer.custom_action("DailyTrainingInitialize")
class DailyTrainingInitialize(CustomAction):
    def run(self, context, argv):
        try:
            start = context.get_node_data("DailyTrainingClickCenterStart")
            if not isinstance(start, dict) or not isinstance(start.get("next"), list):
                raise ValueError("无法读取调教目标，禁止回退为默认次数")
            # Native GetNodeData serializes next entries as node-attribute objects,
            # even when Interface originally supplied simple node-name strings.
            targets = {
                entry.get("name") if isinstance(entry, dict) else entry
                for entry in start["next"] if isinstance(entry, (str, dict))
            }
            selected = targets & {"DailyTrainingClickCenterAllPoints", "DailyTrainingClickCenterSlow"}
            if len(selected) != 1:
                raise ValueError("调教目标缺失或冲突，禁止回退为默认次数")
            all_points = "DailyTrainingClickCenterAllPoints" in selected
            limit = None
            if not all_points:
                slow = context.get_node_data("DailyTrainingClickCenterSlow") or {}
                limit = slow.get("max_hit")
                if type(limit) is not int or not 1 <= limit <= 100:
                    raise ValueError("指定次数必须为1–100")
            scope = context.get_node_data("DailyTrainingConfigItemScope") or {}
            expected = scope.get("recognition", {}).get("param", {}).get("expected", [])
            common_first = bool(expected and expected[0] == "优先通用道具")
            preference = context.get_node_data("DailyTrainingConfigPreferTierThree") or {}
            prefer_tier_three = preference.get("attach", {}).get("prefer_tier_three") is True
            priority = context.get_node_data("DailyTrainingConfigPriority") or {}
            fallback = context.get_node_data("DailyTrainingConfigPriorityFallback") or {}
            group = priority.get("attach", {}).get("group", 0)
            if type(group) is not int or not 0 <= group <= 7:
                raise ValueError("调教分组必须为1–7")
            session = TrainingSession(
                group=group,
                regular_fallback=fallback.get("attach", {}).get("regular") is not False,
                prefer_tier_three=prefer_tier_three,
                mode="all" if all_points else "count", limit=limit,
                tabs=("common", "event") if common_first else ("event", "common"),
                item_tier=3 if prefer_tier_three else None,
            )
            _SESSIONS.start(context, session)
            plan = "使用可消耗的点数（次数待首次读取点数后确定）" if all_points else f"调教{limit}次"
            _log(
                session,
                f"本轮计划{plan}，跨房间累计，预留{ENERGY_RESERVE}点调教点。"
                "按画面计算安全连点批次，核对实际消耗后补漏点。"
                "禁用桃子与高价值道具，禁止购买及补充能量。"
                + ("按三级、二级、一级顺序使用道具，确认两栏同级耗尽后再降档。" if prefer_tier_three else ""),
            )
            return True
        except Exception as error:
            print(f"[调教] 初始化失败：{error}", flush=True)
            return False


@AgentServer.custom_action("DailyTrainingPrepareFailureResume")
class DailyTrainingPrepareFailureResume(CustomAction):
    def run(self, context, argv):
        session = _session(context)
        if session.pending is not None:
            _log(session, "继续任务：上一批消耗仍未结清，保留账目，停止继续消耗。")
            return False
        if session.stop == RETRYABLE_READ_STOP:
            session.stop = ""
            session.read_failures = 0
        if session.stop and not session.can_finish_on_main:
            _log(session, f"继续任务：安全停止条件仍有效。{session.stop}")
            return False
        _log(session, f"继续任务：保留本轮已确认{session.confirmed}次、已发出{session.issued}次及原目标。")
        return True


@AgentServer.custom_recognition("DailyTrainingState")
class DailyTrainingState(CustomRecognition):
    def analyze(self, context, argv):
        try:
            session = _session(context)
            mode = _param(argv.custom_recognition_param).get("mode", "active")
            stopped = bool(session.stop) and (session.pending is None or session.settlement_abandoned)
            if mode == "finished":
                hit = stopped or session.reenter
            elif mode == "no_items":
                hit = session.no_items and session.pending is None
            elif mode == "items_used":
                hit = session.confirmed > 0 and not session.no_items
            elif mode == "goal_met":
                hit = stopped and session.can_finish_on_main
            elif mode == "incomplete":
                hit = stopped and not session.can_finish_on_main
            elif mode == "no_target":
                hit = session.no_target and session.pending is None
            elif mode == "clear_group":
                # The next room visit resets the filters after reopening the panel.
                hit = stopped and session.group_filter_active
            elif mode == "reenter":
                hit = session.reenter
            elif mode == "uncertain":
                hit = bool(session.stop) and session.pending is not None
            elif mode == "active":
                hit = not stopped and not session.reenter
            else:
                hit = False
            return CustomRecognition.AnalyzeResult(
                box=(0, 0, 720, 1280) if hit else None,
                detail={
                    "mode": mode, "goal": session.mode, "limit": session.limit, "reason": session.stop,
                    "confirmed": session.confirmed, "issued": session.issued, "goal_met": session.goal_met,
                },
            )
        except Exception as error:
            return CustomRecognition.AnalyzeResult(box=None, detail={"error": str(error)})


@AgentServer.custom_action("DailyTrainingStep")
class DailyTrainingStep(CustomAction):
    def run(self, context, argv):
        session = _session(context)
        try:
            image = capture_frame(context)
            if image is None:
                raise RuntimeError("截图失败")
            _step(context, image, session)
            return True
        except Exception as error:
            session.stop = str(error)
            _log(session, f"停止调教：{error}；不再发出资源点击，保留已有消耗账目。")
            if session.mode == "fallback" or isinstance(error, SettlementError):
                session.settlement_abandoned = session.pending is not None
                return True
            return False


@AgentServer.custom_action("DailyTrainingEnterRoom")
class DailyTrainingEnterRoom(CustomAction):
    def run(self, context, argv):
        try:
            session = _session(context)
            if session.pending or session.stop:
                return False
            _, y = _center(argv.box)
            session.room = min(3, max(1, (y - 120 + 85) // 170 + 1))
            session.capacity = None
            session.empty_tiers.clear()
            session.empty_tabs.clear()
            session.unresolved_tabs.clear()
            session.selection = None
            session.selection_probe = None
            session.selection_tries = 0
            session.finish_probe_until = 0.0
            session.finish_deadline = None
            session.story_declined = False
            session.item_tier = 1 if session.mode == "fallback" else (3 if session.prefer_tier_three else None)
            session.tier_has_stock_that_would_overflow = False
            session.item_read_failures = 0
            session.read_failures = 0
            session.zero_batches = 0
            session.finishing_item_used = False
            _click(context, (360, min(570, y + 65)))
            return True
        except Exception as error:
            print(f"[调教] 进入房间失败：{error}", flush=True)
            return False


@AgentServer.custom_action("DailyTrainingClickBonusFilter")
class DailyTrainingClickBonusFilter(CustomAction):
    def run(self, context, argv):
        try:
            session = _session(context)
            _click(context, _center(argv.box))
            session.bonus_filter_clicked_at = time.monotonic()
            session.bonus_label_seen = False
            if _param(argv.custom_action_param).get("reason") == "empty":
                _use_priority_fallback(session, "未找到可调教的加成角色")
            return True
        except Exception as error:
            print(f"[调教] 点击筛选按钮失败：{error}", flush=True)
            return False


@AgentServer.custom_action("DailyTrainingPriorityFallback")
class DailyTrainingPriorityFallback(CustomAction):
    def run(self, context, argv):
        session = _session(context)
        kind = _param(argv.custom_action_param).get("kind")
        if kind == "bonus_missing":
            _use_priority_fallback(session, "3秒内未找到加成角色菜单")
        elif kind == "empty_after_fallback":
            if session.pending is not None or session.stop or session.group_filter_active:
                return False
            session.no_target = True
            session.stop = "可调教列表为空"
            _log(session, "未找到可调教角色，返回主页后继续下一项。")
        else:
            return False
        return True


@AgentServer.custom_action("DailyTrainingReportResult")
class DailyTrainingReportResult(CustomAction):
    def run(self, context, argv):
        session = _session(context)
        failed = _param(argv.custom_action_param).get("failed") is True
        plan = f"计划{session.limit}次" if session.limit is not None else "计划次数未确定"
        if not failed and session.no_target:
            result = "无可调教角色，已返回主页，继续当前账号的下一项"
        elif session.goal_met:
            result = "已达成" if not failed else "次数已达成，任务流程异常结束"
        else:
            result = "未达成" if failed else "提前结束，未达成计划"
        pending = "，另有一批消耗待核对" if session.pending is not None else ""
        reason = f" {session.stop}。" if session.stop and not session.goal_met else ""
        if failed and not session.goal_met and not reason:
            reason = " 任务流程异常结束。"
        _log(session, f"本轮调教结束。{plan}，实际确认完成{session.confirmed}次{pending}，{result}。{reason}")
        return True


@AgentServer.custom_action("DailyTrainingResetGroupSelection")
class DailyTrainingResetGroupSelection(CustomAction):
    def run(self, context, argv):
        try:
            point = _center(argv.box)
            _click(context, point)
            time.sleep(0.15)
            if context.tasker.stopping:
                return False
            _click(context, point)
            return True
        except Exception as error:
            print(f"[调教] 双击恢复默认失败：{error}", flush=True)
            return False


@AgentServer.custom_recognition("DailyTrainingGroupFilterState")
class DailyTrainingGroupFilterState(CustomRecognition):
    def analyze(self, context, argv):
        def result(box=None, **detail):
            return CustomRecognition.AnalyzeResult(box=box, detail=detail)

        def off_box(group):
            node = PREFIX + "RequestedGroupOff"
            override = {node: {"recognition": {"param": {
                "template": f"DailyTraining/Group{group}Off720.png",
                "roi": list(GROUP_BUTTON_ROIS[group - 1]),
            }}}}
            match = context.run_recognition(node, argv.image, override)
            if match is None:
                raise RuntimeError(f"第{group}组未选中状态识别未能启动")
            return match.box if match.hit else None

        try:
            group = _session(context).group
            if not 1 <= group <= len(GROUP_BUTTON_ROIS):
                return result(reason="missing_group")
            if not find_match(context, argv.image, "__DailyCharacterUpgradeFilterTitle", strict=True):
                return result(reason="filter_closed")
            for anchor in ("GroupLabel", "UnmarkedLabel", "ProgressAtBottom"):
                if not _find(context, argv.image, anchor):
                    return result(reason="mark_section_not_at_bottom", missing=anchor)
            if _find(context, argv.image, "UnmarkedChecked"):
                return result(reason="unmarked_included")
            if not _find(context, argv.image, "UnmarkedUnchecked"):
                return result(reason="unmarked_checkbox_unknown")

            mode = _param(argv.custom_recognition_param).get("mode")
            target_off = off_box(group)
            if mode == "requested_off" and target_off is None:
                return result(reason="requested_group_already_active", group=group)
            if mode == "isolated" and target_off is not None:
                return result(reason="requested_group_off", group=group)
            # Only the requested group may change. An unexpected selection in
            # another slot blocks the operation instead of toggling more groups.
            for other in range(1, len(GROUP_BUTTON_ROIS) + 1):
                if other != group and off_box(other) is None:
                    return result(reason="other_group_not_off", group=other)
            if mode == "requested_off":
                return result(target_off, group=group)
            if mode == "isolated":
                return result(GROUP_BUTTON_ROIS[group - 1], group=group)
            return result(reason="invalid_group_filter_mode")
        except Exception as error:
            return result(reason="group_state_unavailable", error=str(error))


@AgentServer.custom_action("DailyTrainingConfirmGroupFilter")
class DailyTrainingConfirmGroupFilter(CustomAction):
    def run(self, context, argv):
        try:
            session = _session(context)
            params = _param(argv.custom_action_param)
            active = params.get("active") is True
            box = argv.box
            if active:
                # The confirm button can stay still while the group controls change.
                image = capture_frame(context)
                match = None if image is None else find_match(context, image, "DailyTrainingApplyNotMax", strict=True)
                if not match:
                    _log(session, "提交前未能确认仅选中指定分组、排除未标记角色且进度为可调教，取消提交。")
                    return False
                box = match.box
            _click(context, _center(box))
            session.group_filter_active = active
            if active:
                _log(session, f"已排除未标记角色，提交第{session.group}组可调教角色筛选。")
            if params.get("empty") is True:
                _use_priority_fallback(session, f"未找到第{session.group}组可调教角色")
            return True
        except Exception as error:
            print(f"[调教] 分组筛选操作失败：{error}", flush=True)
            return False


@AgentServer.custom_recognition("DailyTrainingBonusMenuMissing")
class DailyTrainingBonusMenuMissing(CustomRecognition):
    def analyze(self, context, argv):
        session = _session(context)
        clicked_at = session.bonus_filter_clicked_at
        if clicked_at is None or session.bonus_label_seen:
            return None

        title = context.run_recognition("__DailyCharacterUpgradeFilterTitle", argv.image)
        if title is None or not title.hit or title.box is None:
            return None

        # The filter may reopen scrolled. Look throughout the visible pane
        # before declaring the bonus row missing from the usual top position.
        label = context.run_recognition("__DailyCharacterUpgradeBonusLabel", argv.image)
        if label is None:
            return None
        if label.hit:
            session.bonus_label_seen = True
            return None
        if time.monotonic() - clicked_at < BONUS_FILTER_WAIT:
            return None
        return CustomRecognition.AnalyzeResult(box=title.box, detail={"reason": "bonus_menu_missing"})


@AgentServer.custom_action("DailyTrainingFilterArrow")
class DailyTrainingFilterArrow(CustomAction):
    def run(self, context, argv):
        try:
            _, y = _center(argv.box)
            if not 720 <= y <= 970:
                return False
            _click(context, (585, y))
            return True
        except Exception as error:
            print(f"[调教] 切换筛选失败：{error}", flush=True)
            return False


@AgentServer.custom_action("DailyTrainingClosePrompt")
class DailyTrainingClosePrompt(CustomAction):
    def run(self, context, argv):
        try:
            session = _session(context)
            kind = _param(argv.custom_action_param).get("kind")
            if kind in {"energy", "shortage"}:
                if kind == "energy" and not session.stop and session.pending is None:
                    session.energy_reserve_reached = True
                session.stop = "点数不足" if kind == "energy" else "道具不足或出现购买提示"
                image = capture_frame(context)
                if image is None:
                    return False
                close = _find(context, image, "SafeModalClose")
                if close:
                    _click(context, _center(close.box))
                else:
                    if not android_back(context):
                        return False
                _log(session, f"检测到{session.stop}，仅关闭弹窗；不购买、不补充能量。")
            elif kind in {"story", "limit"}:
                _click(context, _center(argv.box))
                if kind == "story" and not session.story_declined:
                    session.story_declined = True
                    session.finish_deadline = time.monotonic() + STORY_FOLLOWUP_WAIT
                elif kind == "limit":
                    session.finish_deadline = max(session.finish_deadline or 0, time.monotonic() + STORY_FOLLOWUP_WAIT)
                _log(session, "检测到剧情邀请，选择取消，复查房间状态。" if kind == "story" else "检测到已达到调教上限，关闭提示，复查本批消耗。")
            else:
                return False
            return True
        except Exception as error:
            print(f"[调教] 弹窗处理失败：{error}", flush=True)
            return False


@AgentServer.custom_action("DailyTrainingFinishRoom")
class DailyTrainingFinishRoom(CustomAction):
    def run(self, context, argv):
        _finish_room(_session(context), None)
        return True


@AgentServer.custom_action("DailyTrainingPrepareNextVisit")
class DailyTrainingPrepareNextVisit(CustomAction):
    def run(self, context, argv):
        session = _session(context)
        if not session.reenter or session.pending or session.stop:
            return False
        for suffix in VISIT_HIT_LIMITS:
            node = "DailyTraining" + suffix
            if context.get_hit_count(node) > 0 and not context.clear_hit_count(node):
                return False
        session.reenter = False
        session.finish_probe_until = 0.0
        session.finish_deadline = None
        session.story_declined = False
        session.group_filter_active = False
        session.bonus_filter_clicked_at = None
        session.bonus_label_seen = False
        return True
