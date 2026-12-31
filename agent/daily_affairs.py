"""Route daily tickets and reconcile sweeps, battles, and shop exchanges.

Pipeline owns navigation. This module only selects an observed control and keeps
the resource ledger shared by recovery attempts on the same controller.
"""

import hashlib
import json
import os
import re
import time
from dataclasses import dataclass, field
from datetime import date, timedelta
from pathlib import Path
from tempfile import NamedTemporaryFile
from typing import NamedTuple

from bootstrap import configure_runtime

configure_runtime()

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition
from maa.pipeline import JOCR

from common import ControllerSessions, param_dict, param_mode
from maa_ops import android_back, box_center, check_frame, click_point, find_match, recognition_detail, swipe_points


KINDS = ("War", "Intel", "Commerce")
LABELS = {"War": "战争演习-特IV", "Intel": "情报搜集-高", "Commerce": "商业贸易-特IV"}
PREFIX = "__DailyAffairs"
PAGE_BOX = (0, 0, 720, 1280)
SWEEP_INTERVAL = timedelta(days=2)
MODE_LABELS = {"sweep": "扫荡", "battle": "出征", "sell": "卖出门票"}
CONFIRMED = "已确认门票按预期扣除，扫荡完成"
CONFIRMED_LINES = {f"[每日政务] {label}：{CONFIRMED}。": kind for kind, label in LABELS.items()}
LOG_ENTRY = re.compile(r"^\[(?P<day>\d{4}-\d{2}-\d{2}) [^\]]+\]\[INF\] ")


TICKET_LIMIT = 3
NAVIGATION_LIMIT = 3
SCROLL_LIMIT = 6
SUBMIT_WAIT = 20
BATTLE_WAIT = 180
NAVIGATION = frozenset({"expedition", "current_tab", "select_affairs", "enter_affairs", "category", "stage", "open_sweep"})
INTERRUPTIONS = (
    "TkfmRecoveryReturnTitleTarget", "TkfmRecoverySessionExpiredTarget",
    "GameCloseGift", "GameCloseAnnouncement", "GameCloseEventSignIn",
    "TkfmRecoveryMonthlyCardTarget", "TkfmRecoveryExitGameTarget",
)


class Decision(NamedTuple):
    mode: str
    box: tuple
    detail: dict

    @property
    def command(self):
        return self.detail.get("command", self.mode)


@dataclass
class AffairsSession:
    selected: tuple[str, ...]
    modes: dict[str, str]
    history_path: Path | None = None
    account_mode: bool = False
    daily_confirmed: bool = False
    last_sweeps: dict[str, date] = field(default_factory=dict)
    done: dict[str, str] = field(default_factory=dict)
    reserved: dict[str, int] = field(default_factory=dict)
    pending: dict | None = None
    opened: str | None = None
    maximized: int = 0
    leaving_category: str | None = None
    handed_off: bool = False
    actions: dict[tuple[str, str], int] = field(default_factory=dict)
    cached_key: bytes | None = None
    cached_at: float = 0
    cached_decision: Decision | None = None
    first_changed_frame: float | None = None

    @property
    def current(self):
        return next((kind for kind in self.selected if kind not in self.done), None)

    def reserve(self, kind, amount, **receipt):
        # Reserve before sending the input. A missing acknowledgement never grants a retry.
        used = self.reserved.get(kind, 0)
        if self.pending is not None or kind != self.current or kind not in KINDS:
            return False
        if type(amount) is not int or amount <= 0 or used + amount > TICKET_LIMIT:
            return False
        self.reserved[kind] = used + amount
        self.pending = {**receipt, "time": time.monotonic()}
        return True


_SESSIONS = ControllerSessions[AffairsSession]()


def _session(context):
    return _SESSIONS.require(context)


def _write_sweep_history(path: Path, last_sweeps: dict[str, date]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    temp_path = None
    try:
        with NamedTemporaryFile(mode="w", encoding="utf-8", dir=path.parent, delete=False) as stream:
            temp_path = Path(stream.name)
            json.dump({kind: day.isoformat() for kind, day in last_sweeps.items()}, stream)
            stream.write("\n")
            stream.flush()
            os.fsync(stream.fileno())
        temp_path.replace(path)
    finally:
        if temp_path is not None:
            temp_path.unlink(missing_ok=True)


def _read_sweep_history(path: Path, logs_dir: Path, instance_id: str, today: date) -> dict[str, date]:
    try:
        stored = json.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError:
        stored = {}
    if not isinstance(stored, dict):
        raise ValueError("扫荡日期记录格式无效")
    last_sweeps = {kind: date.fromisoformat(stored[kind]) for kind in KINDS if kind in stored}
    previous = last_sweeps.copy()

    # Older releases confirmed consumption in the frontend log. Only recent
    # dates can affect the interval, including size-rotated files for those days.
    for days_ago in range(SWEEP_INTERVAL.days):
        day = today - timedelta(days=days_ago)
        prefix = f"log-{day:%Y%m%d}"
        for log in logs_dir.glob(f"{prefix}*.log"):
            with log.open(encoding="utf-8-sig", errors="replace") as stream:
                for line in stream:
                    if CONFIRMED not in line:
                        continue
                    match = LOG_ENTRY.match(line)
                    if match is None or match["day"] != day.isoformat():
                        continue
                    tags, _, message = line[match.end():].rstrip().partition("] [每日政务] ")
                    kind = CONFIRMED_LINES.get("[每日政务] " + message)
                    if kind is None or last_sweeps.get(kind, date.min) >= day:
                        continue
                    tags = dict(re.findall(r"\[([^=\[\]]+)=([^\]]*)", tags))
                    instance = tags.get("inst", "")
                    if tags.get("src") == "Agent" and (instance == instance_id or instance.endswith("/" + instance_id)):
                        last_sweeps[kind] = day
    if last_sweeps != previous:
        _write_sweep_history(path, last_sweeps)
    return last_sweeps


def _find(context, image, name, roi=None):
    return find_match(context, image, PREFIX + name, roi)


def _integer(context, image, roi):
    result = context.run_recognition_direct(
        "OCR", JOCR(expected=[], roi=tuple(roi), only_rec=True, threshold=0.3), image
    )
    if result is None:
        return None
    text = "".join(item.text for item in (result.all_results or []) if getattr(item, "text", ""))
    text = re.sub(r"\s+", "", text).replace("，", ",")
    if not re.fullmatch(r"\d+|\d{1,3}(?:,\d{3})+", text):
        return None
    return int(text.replace(",", ""))


def _highest_row(context, image, kind):
    level = _find(context, image, kind + "Level")
    titles = _find(context, image, kind + "Stage") if level else None
    if not titles:
        return None
    # A level belongs to the title immediately below it, not a similar row elsewhere.
    matches = [row for row in titles.filtered_results if any(
        39 <= tuple(row.box)[1] - tuple(header.box)[1] <= 57
        for header in level.filtered_results
    )]
    return matches[0] if len(matches) == 1 else None


def _tickets(context, image):
    result = context.run_recognition_direct(
        "OCR", JOCR(expected=[], roi=(369, 0, 75, 42), only_rec=True, threshold=0.3), image
    )
    if result is None:
        return None
    text = "".join(item.text for item in (result.all_results or []) if getattr(item, "text", ""))
    match = re.fullmatch(r"\s*([0-3])\s*[/／]\s*3\s*", text)
    return int(match[1]) if match else None


def _stamina(context, image):
    result = context.run_recognition_direct(
        "OCR", JOCR(expected=[], roi=(500, 0, 125, 42), only_rec=True, threshold=0.3), image
    )
    if result is None:
        return None
    text = "".join(item.text for item in (result.all_results or []) if getattr(item, "text", ""))
    match = re.fullmatch(r"\s*(\d+)\s*[/／]\s*(\d+)\s*", text)
    return int(match[1]) if match else None


def _snapshot(context, image, kind, title, start):
    _, y, _, h = title.box
    top, bottom = y + h, start.box[1]
    width = image.shape[1]
    if bottom - top < 90:
        return None
    values, rows = {}, []
    for field, icon in (("ticket", kind), ("coupon", "Coupon"), ("stamina", "Stamina")):
        matches = _find(context, image, icon + "PreviewIcon", (0, top, width, bottom - top))
        boxes = sorted((tuple(r.box) for r in matches.filtered_results), key=lambda b: b[1]) if matches else []
        if len(boxes) != 2:
            return None
        for suffix, (x, iy, iw, ih) in zip(("", "_after"), boxes):
            # The number belongs to the pill immediately to the right of this icon.
            left = x + iw
            right = x + 121
            if right > width:
                return None
            values[field + suffix] = _integer(context, image, (left, iy + ih // 2 - 16, right - left, 33))
        rows.append(tuple(b[1] + b[3] // 2 for b in boxes))
    before, after = zip(*rows)
    if (max(before) - min(before) > 10 or max(after) - min(after) > 10
            or min(after) - max(before) < 44 or any(v is None for v in values.values())):
        return None
    gap = min(before) - top
    if 30 <= gap <= 95:
        # Compact panel: the resource row follows the title without a selector.
        return values | {"count": 1}, True, None
    if gap <= 95:
        return None
    selector = (0, top, width, gap - 20)
    diamond = _find(context, image, "MaxDiamond", selector)
    if not diamond:
        return None
    result = context.run_recognition_direct(
        "OCR", JOCR(expected=[], roi=selector, threshold=0.3), image
    )
    counts = [m[1] for item in (result.all_results or [])
              if (m := re.fullmatch(r"扫荡([1-3])次", re.sub(r"\s+", "", item.text or "")))] if result else []
    return (values | {"count": int(counts[0])}, False, diamond) if len(counts) == 1 else None


def _choice(mode, target=PAGE_BOX, **detail):
    return Decision(mode, tuple(target), detail)


def _decide(context, image, session):
    # Native alternatives share a frame. Reuse its observations for this short
    # round only; action invalidation and the clock prevent stale pending timers.
    key = hashlib.blake2b(image.tobytes(), digest_size=16).digest()
    if session.cached_key == key and time.monotonic() - session.cached_at < 1:
        return session.cached_decision
    decision = _observe(context, image, session)
    if decision:
        mode, _, detail = decision
        kind = session.current
        if kind and (mode in NAVIGATION or detail.get("wrong_stage")) and session.actions.get((kind, mode), 0) >= NAVIGATION_LIMIT:
            status = "；上次提交未确认，不再提交" if session.pending else ""
            decision = _choice("skip", reason=f"同一项导航已尝试3次仍未推进，跳过本项{status}")
    session.cached_key, session.cached_decision = key, decision
    session.cached_at = time.monotonic()
    return decision


def _market_click(command, match, **detail):
    return _choice("market_click", match.box, command=command, **detail)


def _market_card(context, image, kind):
    icon = _find(context, image, "Market" + kind)
    if not icon:
        return None, None
    x, y, _, height = map(int, icon.box)
    title_roi = (x + 43, y - 44, 78, 38)
    if y < 331 or x + 164 >= image.shape[1]:
        return None, None
    silver = _find(context, image, "MarketCardSilver", title_roi)
    if not silver:
        return None, None
    # Adjacent digits are a status signal. The ticket icon identifies the card.
    color_roi = image[y:y + height, x + 122:x + 164, :3]
    blue, green, red = color_roi.transpose(2, 0, 1)
    if ((red >= 170) & (green <= 65) & (blue <= 70)).sum() >= 12:
        return silver, "empty"
    if ((red >= 215) & (green >= 215) & (blue >= 215)).sum() >= 12:
        return silver, "available"
    return silver, None


def _market_purchase(context, image, session, kind, purchase):
    close = _find(context, image, "MarketClose")
    if session.pending:
        if time.monotonic() - session.pending["time"] < SUBMIT_WAIT:
            return _choice("pending_wait")
        return _market_click("close", close, skip="兑换提交后仍在购买页，停止重复提交") if close else None
    if session.opened != kind:
        return _market_click("close", close) if close else None

    y = int(purchase.box[1])
    unit_icon = _find(context, image, "MarketModal" + kind, (165, y - 55, 53, 52))
    demand_icon = _find(context, image, "MarketModal" + kind, (477, y - 55, 53, 52))
    if not unit_icon or not demand_icon or _integer(context, image, (278, y - 48, 34, 32)) != 1:
        return _market_click("close", close, skip="未确认购买页的同类票券及单价") if close else None

    demand = _integer(context, image, (586, y - 48, 42, 32))
    plus = _find(context, image, "MarketPlus")
    if plus:
        py = int(plus.box[1])
        maximum = _integer(context, image, (540, py + 50, 61, 30))
        if maximum is None or demand is None or not 1 <= demand <= maximum <= 3:
            return _market_click("close", close, skip="未确认本类门票的兑换数量") if close else None
        if demand < maximum:
            if session.actions.get((kind, "plus"), 0) >= 4:
                return _market_click("close", close, skip="兑换数量未能加到上限") if close else None
            return _market_click("plus", plus)
    elif y >= 812 or demand != 1:
        return _market_click("close", close, skip="未确认单份兑换布局及数量") if close else None
    return _market_click("buy", purchase, count=demand)


def _market_observe(context, image, session, kind):
    if _find(context, image, "MarketRewardTitle"):
        if not session.pending or not _find(context, image, "MarketRewardCoin"):
            return None
        confirm = _find(context, image, "MarketRewardConfirm")
        return _market_click("confirm", confirm) if confirm else None

    purchase = _find(context, image, "MarketBuy")
    if purchase:
        if kind is not None and _find(context, image, "MarketSilverTitle"):
            return _market_purchase(context, image, session, kind, purchase)
        close = _find(context, image, "MarketClose")
        return _market_click("close", close) if close else None

    baal = _find(context, image, "MarketBaalSelected")
    shop_tab = _find(context, image, "MarketBaal") if not baal else None
    special = _find(context, image, "MarketSpecial") if not (baal or shop_tab) else None
    castle = _find(context, image, "MarketCastle")
    if castle and (baal or shop_tab or special):
        if kind is None:
            return _choice("return_home", castle.box)
        if baal:
            silver, status = _market_card(context, image, kind)
            if status == "empty":
                if session.pending:
                    count = session.pending["count"]
                    return _choice("settled", reason=f"门票已清空，兑换{count}张，获得{count * 8000:,}银币")
                return _choice("skip", reason="巴尔商行显示费用为红色，当前无票", no_tickets=True)
            if status == "available" and not session.pending:
                if session.actions.get((kind, "card"), 0) >= 3:
                    return _choice("skip", reason="未能打开对应门票兑换卡")
                return _market_click("card", silver)
            if silver and session.pending and time.monotonic() - session.pending["time"] < SUBMIT_WAIT:
                return _choice("pending_wait")
            if silver and session.pending:
                return _choice("skip", reason="未确认门票清空，保留提交记录")
            scans = session.actions.get((kind, "market_scroll"), 0)
            if scans < 10:
                return _choice("market_scroll", down=scans < 5)
            return _choice("skip", reason="未找到可确认状态的对应门票卡片")
        command = "baal" if shop_tab else "special"
        if session.actions.get((kind, command), 0) >= 3:
            return _choice("skip", reason="未能进入巴尔商行")
        return _market_click(command, shop_tab or special)

    home = find_match(context, image, "CommonMainReady")
    if home:
        if kind is None:
            return _choice("handoff")
        if session.actions.get((kind, "mall"), 0) >= 3:
            return _choice("skip", reason="未能进入商城")
        shop = find_match(context, image, "__DailyShopMainButton")
        return _market_click("mall", shop) if shop else None
    back_to_main = _find(context, image, "Castle")
    if back_to_main:
        return _choice("return_home", back_to_main.box)
    back = _find(context, image, "Back")
    return _choice("back", back.box) if back else None


def _ticket_receipt(pending, tickets, *, battle):
    """List and detail must agree on what counts as a confirmed debit."""
    if battle:
        before = pending["before"]
        if tickets == before - 1:
            return _choice("manual_settled", tickets=tickets)
        if tickets < before or time.monotonic() - pending["time"] >= BATTLE_WAIT:
            return _choice("skip", reason="出征后门票扣除未确认，停止追加出征")
    else:
        snapshot = pending["snapshot"]
        if tickets == snapshot["ticket_after"]:
            return _choice("settled", tickets=tickets)
        if tickets < snapshot["ticket"]:
            return _choice("skip", reason="门票扣除与预期不一致，停止本项追加消耗")
        if time.monotonic() - pending["time"] >= SUBMIT_WAIT:
            return _choice("skip", reason="提交后未确认门票扣除，保留已提交额度")
    return _choice("pending_wait")


def _manual_detail(context, image, session, kind, tickets):
    if tickets == 0:
        return _choice("skip", reason="门票为0，正常跳过", no_tickets=True)
    if session.reserved.get(kind, 0) >= TICKET_LIMIT:
        return _choice("skip", reason="已达到本轮出征上限")
    stamina = _stamina(context, image)
    if stamina == 0:
        return _choice("skip", reason="当前体力为0，正常跳过")
    if stamina is None:
        return None
    start = find_match(context, image, "__DailyStaminaTrainingStartButton")
    return _choice("manual_start", start.box, tickets=tickets) if start else None


def _sweep_settings(context, image, session, kind, settings):
    close = _find(context, image, "SettingsClose")
    if session.modes.get(kind) != "sweep" or session.leaving_category or session.opened != kind:
        return _choice("close_sweep", close.box) if close else None
    if session.pending:
        if time.monotonic() - session.pending["time"] >= SUBMIT_WAIT:
            return _choice("close_sweep", close.box, skip="提交后20秒仍停在设置页，保留额度，不重复提交") if close else None
        return _choice("pending_wait")
    start = _find(context, image, "SweepStart")
    preview = _snapshot(context, image, kind, settings, start) if start else None
    if preview is None:
        return None
    return _sweep_preview(session, kind, start, close, *preview)


def _sweep_preview(session, kind, start, close, snapshot, single, diamond):
    remaining = TICKET_LIMIT - session.reserved.get(kind, 0)
    maximum = min(snapshot["ticket"], snapshot["coupon"], snapshot["stamina"], remaining)
    if maximum <= 0:
        if not close:
            return None
        if snapshot["ticket"] == 0:
            return _choice("close_sweep", close.box, skip="扫荡设置显示门票为0，正常跳过", no_tickets=True)
        return _choice("close_sweep", close.box, skip="扫荡券、体力或本轮额度不足")
    if single and (maximum != 1 or snapshot["stamina"] - snapshot["stamina_after"] != 1):
        return None
    if not single and (session.maximized == 0 or snapshot["count"] != maximum):
        if session.maximized >= 3:
            return _choice("close_sweep", close.box, skip="最大次数未能正确选中") if close else None
        return _choice("maximize", diamond.box)
    count = snapshot["count"]
    if not (
        1 <= count <= TICKET_LIMIT and 0 <= snapshot["ticket_after"] < snapshot["ticket"] <= TICKET_LIMIT
        and snapshot["ticket"] - snapshot["ticket_after"] == count
        and snapshot["coupon"] - snapshot["coupon_after"] == count
        and snapshot["coupon_after"] >= 0 and snapshot["stamina_after"] >= 0
    ):
        return None
    return _choice("submit", start.box, snapshot=snapshot, single=single)


def _stage_detail(context, image, session, kind, sweep):
    tickets = _tickets(context, image)
    if tickets is None:
        return None
    battle = session.modes.get(kind) == "battle"
    if session.pending:
        return _ticket_receipt(session.pending, tickets, battle=battle)
    if battle:
        return _manual_detail(context, image, session, kind, tickets)
    if tickets == 0:
        return _choice("skip", reason="门票为0，正常跳过", no_tickets=True)
    if not sweep:
        return None
    if session.reserved.get(kind, 0):
        return _choice("skip", reason="本项已有提交记录，不重复消耗")
    stamina = _stamina(context, image)
    if stamina is None:
        return None
    if stamina == 0:
        return _choice("skip", reason="当前体力为0，不用药、不购买，正常跳过")
    return _choice("open_sweep", sweep.box)


def _scroll_or_skip(session, kind, reason):
    if session.actions.get((kind, "scroll"), 0) < SCROLL_LIMIT:
        return _choice("scroll")
    return _choice("skip", reason=reason)


def _stage_list(context, image, session, kind):
    tickets = _tickets(context, image)
    if session.modes.get(kind) == "battle" and session.pending and tickets is not None:
        receipt = _ticket_receipt(session.pending, tickets, battle=True)
        # On an unchanged list re-open the detail for reconciliation, not a new submit.
        if receipt.mode != "pending_wait":
            return receipt
    if not session.pending and tickets == 0:
        return _choice("skip", reason="列表显示本类门票0/3，直接跳过", no_tickets=True)
    stage = _highest_row(context, image, kind)
    if stage:
        return _choice("stage", stage.box, score=round(stage.score, 3))
    return _scroll_or_skip(session, kind, "最高门票关卡未找到或未解锁，不降级消耗")


def _navigation(context, image, session, kind, castle):
    category = _find(context, image, kind + "Category")
    if category and castle:
        return _choice("category", category.box)
    if castle and any(_find(context, image, item + "Category") for item in KINDS):
        return _scroll_or_skip(session, kind, "未找到所选日常分类")

    enter = _find(context, image, "Enter")
    if enter:
        if _find(context, image, "ActivitySelected"):
            return _choice("enter_affairs", enter.box)
        thumb = _find(context, image, "ActivityThumb")
        if thumb:
            return _choice("select_affairs", thumb.box)
    tab = _find(context, image, "CurrentTab")
    if tab:
        return _choice("current_tab", tab.box)
    if castle and not session.leaving_category:
        return _choice("return_home", castle.box)
    return None


def _stage_or_navigation(context, image, session, kind, castle):
    leaving = session.leaving_category
    if leaving:
        # Only the completed category's confirmed pages may issue an Android BACK.
        if castle and _find(context, image, leaving + "Ticket") and any(
            _find(context, image, name) for name in (leaving + "Detail", leaving + "ListMarker", "OpenSweep")
        ):
            back = _find(context, image, "Back")
            return _choice("system_back", back.box) if back else None
    elif _find(context, image, kind + "Ticket"):
        sweep = _find(context, image, "OpenSweep")
        if _find(context, image, kind + "Detail") and _find(context, image, kind + "DetailRank"):
            return _stage_detail(context, image, session, kind, sweep)
        if sweep and castle:
            back = _find(context, image, "Back")
            return _choice("back", back.box, wrong_stage=True) if back else None
        if castle and _find(context, image, kind + "ListMarker"):
            return _stage_list(context, image, session, kind)
    return _navigation(context, image, session, kind, castle)


def _observe(context, image, session):
    # A recognized page with insufficient evidence must STOP here. Do not fall
    # through a modal to a lower-priority navigation rule on the same frame.
    kind = session.current
    if not check_frame(context, image, absent=INTERRUPTIONS).passed:
        return None
    method = session.modes.get(kind)
    if method == "sell" or (kind is None and _find(context, image, "MarketCastle")):
        return _market_observe(context, image, session, kind)
    if method == "battle" and session.pending:
        if find_match(context, image, "__DailyStaminaBattleResultClear"):
            button = find_match(context, image, "__DailyStaminaReturnMapButton")
            if button:
                return _choice("manual_return", button.box)
        if time.monotonic() - session.pending["time"] < BATTLE_WAIT and find_match(
            context, image, "DailyStaminaBattleInProgress"
        ):
            return _choice("manual_wait")
    result_title = _find(context, image, "ResultTitle")
    if result_title:
        button = _find(context, image, "ResultDone")
        return _choice("result_done", button.box) if button else None

    settings = _find(context, image, "SettingsTitle")
    if settings:
        return _sweep_settings(context, image, session, kind, settings)
    home = context.run_recognition("CommonMainReady", image)
    if home and home.hit:
        if kind is None:
            return _choice("handoff")
        button = _find(context, image, "Expedition")
        return _choice("expedition", button.box) if button else None

    castle = _find(context, image, "Castle")
    if kind is None:
        if castle:
            return _choice("return_home", castle.box)
        back = _find(context, image, "Back")
        return _choice("back", back.box) if back else None
    return _stage_or_navigation(context, image, session, kind, castle)


def _record_date(session, kind):
    today = date.today()
    if session.last_sweeps.get(kind) == today:
        return
    updated = session.last_sweeps | {kind: today}
    try:
        _write_sweep_history(session.history_path, updated)
        session.last_sweeps = updated
    except OSError as error:
        print(f"[每日政务] {LABELS[kind]}的处理日期未能写入。{error}", flush=True)


def _finish_category(session, kind, reason, record_date):
    if record_date:
        _record_date(session, kind)
    else:
        # A safe exit (for example no stamina) is not a completed task for the next login.
        session.daily_confirmed = False
    session.done[kind] = reason
    scope = "[每日政务 / 多账号]" if session.account_mode else "[每日政务]"
    print(f"{scope} {LABELS[kind]}：{reason}。", flush=True)
    session.pending = None
    session.opened = None
    next_kind = session.current
    session.leaving_category = kind if next_kind and session.modes[next_kind] != "sell" else None


@AgentServer.custom_action("DailyAffairsInitialize")
class DailyAffairsInitialize(CustomAction):
    def run(self, context, argv):
        modes = {}
        for kind in KINDS:
            settings = (context.get_node_data("DailyAffairs" + kind + "Config") or {}).get("attach", {})
            mode = settings.get("mode", "sweep")
            if mode in MODE_LABELS:
                modes[kind] = mode
        # Keep battles and sweeps together before entering the shop once.
        selected = tuple(kind for kind in modes if modes[kind] != "sell") + tuple(
            kind for kind in modes if modes[kind] == "sell"
        )
        session = AffairsSession(selected=selected, modes=modes, handed_off=not selected)
        _SESSIONS.start(context, session)
        if not selected:
            return True

        params = param_dict(argv.custom_action_param)
        today = date.today()
        try:
            if not isinstance(params, dict) or not all(params.get(key) for key in ("instance_id", "config_dir", "logs_dir")):
                raise ValueError("缺少当前实例的扫荡记录位置")
            instance_id = params["instance_id"]
            account_id = params.get("account_id")
            session.account_mode = account_mode = account_id is not None
            if account_mode and (not isinstance(account_id, str) or re.fullmatch(r"[a-f0-9]{32}", account_id) is None):
                raise ValueError("账号 ID 格式无效")
            identity = f"{instance_id}\n{account_id}" if account_mode else instance_id
            key = hashlib.sha256(identity.encode("utf-8")).hexdigest()
            session.history_path = Path(params["config_dir"]) / "daily-affairs" / f"{key}.json"
            if account_mode:
                try:
                    stored = json.loads(session.history_path.read_text(encoding="utf-8"))
                    if not isinstance(stored, dict):
                        raise ValueError("扫荡日期记录格式无效")
                    session.last_sweeps = {kind: date.fromisoformat(stored[kind]) for kind in KINDS if kind in stored}
                except (FileNotFoundError, ValueError, TypeError):
                    session.last_sweeps = {}
            else:
                session.last_sweeps = _read_sweep_history(session.history_path, Path(params["logs_dir"]), instance_id, today)
        except (OSError, TypeError, ValueError) as error:
            session.handed_off = True
            print(f"[每日政务] 无法读取门票处理日期，本轮跳过每日政务。{error}", flush=True)
            return True

        scope = "[每日政务 / 多账号]" if account_mode else "[每日政务]"
        eligible = []
        for kind in selected:
            last = session.last_sweeps.get(kind)
            if last is not None and today - last < SWEEP_INTERVAL:
                due = last + SWEEP_INTERVAL
                print(f"{scope} {LABELS[kind]}未到期，跳过。上次确认扣券或无票为 {last:%Y-%m-%d}，{due:%Y-%m-%d} 起再检查。",
                      flush=True)
            else:
                eligible.append(kind)
        session.daily_confirmed = account_mode
        session.selected = tuple(eligible)
        session.handed_off = not eligible
        if eligible:
            names = "、".join(f"{LABELS[kind]}（{MODE_LABELS[modes[kind]]}）" for kind in eligible)
            print(f"{scope} 本轮计划：{names}。每类最多处理3张门票。", flush=True)
        return True


@AgentServer.custom_recognition("DailyAffairsState")
class DailyAffairsState(CustomRecognition):
    def analyze(self, context, argv):
        try:
            session = _session(context)
            mode = param_mode(argv.custom_recognition_param)
            if mode == "daily_confirmed":
                confirmed = session.daily_confirmed and session.handed_off and session.current is None
                return CustomRecognition.AnalyzeResult(box=PAGE_BOX if confirmed else None, detail={"confirmed": confirmed})
            if mode in {"needed", "not_needed"}:
                # A failed session lookup is not evidence that there are no tickets due.
                matches = session.handed_off == (mode == "not_needed")
                return CustomRecognition.AnalyzeResult(
                    box=PAGE_BOX if matches else None, detail={"handed_off": session.handed_off}
                )
            decision = _decide(context, argv.image, session)
            if decision and decision.mode == mode:
                return CustomRecognition.AnalyzeResult(box=decision.box, detail={"mode": mode, **decision.detail})
            return CustomRecognition.AnalyzeResult(box=None, detail={"mode": mode, "observed": decision.mode if decision else "unknown"})
        except Exception as error:
            return CustomRecognition.AnalyzeResult(box=None, detail={"error": str(error)})


def _same_action(mode, decision, argv):
    if decision is None or mode != decision.mode:
        return False
    if mode != "market_click":
        return True
    observed = recognition_detail(argv) or {}
    return tuple(argv.box) == decision.box and observed.get("command", decision.command) == decision.command


def _without_input(session, kind, decision):
    mode, _, detail = decision
    if mode == "pending_wait":
        return True
    if mode == "handoff":
        session.handed_off = True
        print("[每日政务] 本轮日常本处理结束，已确认回到主页。", flush=True)
        return True
    if mode in {"settled", "skip"} and kind:
        _finish_category(session, kind, detail.get("reason", CONFIRMED), mode == "settled" or detail.get("no_tickets"))
        return True
    if mode == "manual_settled":
        _record_date(session, kind)
        session.pending = None
        count = session.reserved[kind]
        if count >= TICKET_LIMIT or detail["tickets"] == 0:
            _finish_category(session, kind, f"已确认出征{count}次，剩余门票{detail['tickets']}张", True)
        else:
            print(f"[每日政务] {LABELS[kind]}：已确认出征{count}次，剩余门票{detail['tickets']}张。", flush=True)
        return True
    return False


def _reserve_submission(session, kind, decision):
    mode, _, detail = decision
    if mode == "manual_start":
        return session.reserve(kind, 1, before=detail["tickets"])
    if decision.command == "buy":
        count = detail["count"]
        if not session.reserve(kind, count, count=count):
            return False
        print(f"[每日政务] {LABELS[kind]}：提交兑换{count}张门票。", flush=True)
    elif mode == "submit":
        snapshot = detail["snapshot"]
        if not session.reserve(kind, snapshot["count"], snapshot=snapshot, result_seen=False):
            return False
        print(
            f"[每日政务] {LABELS[kind]}：{'单次扫荡，无需选择次数' if detail['single'] else '最大次数' + str(snapshot['count'])}；"
            f"门票{snapshot['ticket']}→{snapshot['ticket_after']}，"
            f"扫荡券{snapshot['coupon']}→{snapshot['coupon_after']}，提交扫荡。", flush=True
        )
    elif mode == "result_done" and session.pending:
        session.pending["result_seen"] = True
    return True


def _reserve_action(session, kind, decision):
    action_kind = session.leaving_category if decision.mode == "system_back" else kind
    key = (action_kind or "Done", decision.command)
    limit = {"scroll": SCROLL_LIMIT, "system_back": 4}.get(decision.mode, 12)
    used = session.actions.get(key, 0)
    if used >= limit or not _reserve_submission(session, kind, decision):
        return False
    session.actions[key] = used + 1
    return True


def _send_input(context, decision):
    if decision.mode == "scroll":
        return swipe_points(context, (360, 1080), (360, 420), 450)
    if decision.mode == "market_scroll":
        start, end = (900, 560) if decision.detail["down"] else (560, 900)
        return swipe_points(context, (665, start), (665, end), 460)
    if decision.mode == "system_back":
        return android_back(context)
    point = box_center(decision.box)
    return point is not None and click_point(context, point)


def _after_input(session, kind, decision):
    mode, _, detail = decision
    command = decision.command
    if mode == "stage":
        print(f"[每日政务] {LABELS[kind]}：同一行的等级和名称相符，匹配分{detail['score']}，进入详情核对。", flush=True)
    if detail.get("wrong_stage"):
        print(f"[每日政务] 当前详情与{LABELS[kind]}不符，只退回关卡列表重新选行。", flush=True)
    if mode == "open_sweep":
        session.opened = kind
        session.maximized = 0
    elif mode == "maximize":
        session.maximized += 1
        print(f"[每日政务] {LABELS[kind]}：已点击右侧菱形最大次数按钮，重新读取次数及消耗预览。", flush=True)
    elif command == "card":
        session.opened = kind
    elif command == "close":
        session.opened = None
        if detail.get("skip"):
            _finish_category(session, kind, detail["skip"], False)
    elif mode == "close_sweep":
        session.opened = None
        if kind and detail.get("skip"):
            _finish_category(session, kind, detail["skip"], detail.get("no_tickets"))
    elif mode in {"category", "expedition"}:
        session.leaving_category = None


@AgentServer.custom_action("DailyAffairsAction")
class DailyAffairsAction(CustomAction):
    def run(self, context, argv):
        try:
            session = _session(context)
            mode = param_mode(argv.custom_action_param)
            decision = _decide(context, context.tasker.controller.cached_image, session)
            if not _same_action(mode, decision, argv):
                # A changed frame re-enters the observer, never a blind BACK or handoff.
                now = time.monotonic()
                if session.first_changed_frame is None:
                    session.first_changed_frame = now
                return mode != "handoff" and now - session.first_changed_frame < SUBMIT_WAIT
            session.first_changed_frame = None
            session.cached_key = None
            kind = session.current
            if mode in {"pending_wait", "handoff", "settled", "skip", "manual_settled"}:
                return _without_input(session, kind, decision)
            if context.tasker.stopping or not _reserve_action(session, kind, decision):
                return False
            if not _send_input(context, decision):
                return False
            _after_input(session, kind, decision)
            return True
        except Exception as error:
            print(f"[每日政务] 动作失败：{error}；保留本轮资源账目。", flush=True)
            return False
