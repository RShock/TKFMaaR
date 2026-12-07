"""Choose one reward interaction from each fresh Pipeline frame."""

import re
import time
from dataclasses import dataclass, field

import numpy as np

from bootstrap import configure_runtime

configure_runtime()

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition

from common import param_mode, safe_json_loads
from maa_ops import box_center, click_point, find_match


# (Label, tab left edge, tab top edge, red-dot center X) at 720 × 1280.
TABS = (
    ("每日", 92, 225, 248),
    ("每周", 275, 225, 432),
    ("每月", 458, 225, 615),
    ("个人", 92, 284, 248),
    ("活动", 275, 284, 432),
    ("协会", 458, 284, 615),
)
RED_CLEAR_SECONDS = 2.0
RED_CLEAR_FRAMES = 3
COLLECTION_TIMEOUT_SECONDS = 90
INPUT_INTERVAL_SECONDS = 0.22
HOME_ENTRY_LIMIT = 3
HOME_ENTRY_RETRY_DELAY = 2.5
PAGE_BOX = (0, 0, 720, 1280)


@dataclass
class RewardSession:
    started_at: float | None = None
    confirmation: tuple[str, ...] | None = None
    confirmation_since: float = 0
    last_confirmation_at: float = 0
    confirmation_frames: int = 0
    last_input_at: float = float("-inf")
    last_claim_tab: str | None = None
    inventory_tabs: set[str] = field(default_factory=set)
    popup_closes: dict[tuple[str | None, str], int] = field(default_factory=dict)
    home_open_attempts: int = 0
    last_home_open_at: float = float("-inf")
    closing: bool = False

    def reset_confirmation(self):
        self.confirmation = None

    def observe_confirmation(self, now, remaining_tabs):
        if self.confirmation != remaining_tabs or now - self.last_confirmation_at > RED_CLEAR_SECONDS:
            self.confirmation = remaining_tabs
            self.confirmation_since = now
            self.confirmation_frames = 0
        self.last_confirmation_at = now
        self.confirmation_frames += 1
        return self.confirmation_frames >= RED_CLEAR_FRAMES and now - self.confirmation_since >= RED_CLEAR_SECONDS


_SESSIONS: dict[str, RewardSession] = {}


def _session(context):
    return _SESSIONS[context.tasker.controller.uuid]


def _miss(reason, **detail):
    return CustomRecognition.AnalyzeResult(box=None, detail={"reason": reason, **detail})


def _decision(mode, box, **detail):
    return CustomRecognition.AnalyzeResult(box=box, detail={"mode": mode, **detail})


def _read_tabs(image):
    if image.shape != (1280, 720, 3):
        return None
    selected = []
    red_tabs = []
    for label, left, top, dot_x in TABS:
        # Sample the plain left background, away from both the text and the animated dot.
        blue, green, red = image[top + 12:top + 25, left + 19:left + 33].mean(axis=(0, 1))
        if red <= 175 and blue - red >= 20:
            selected.append(label)
        elif min(blue, green, red) < 190:
            return None

        dot_y = top + 12
        dot = image[dot_y - 7:dot_y + 8, dot_x - 7:dot_x + 8].astype(np.int16)
        blue, green, red = np.moveaxis(dot, -1, 0)
        # A dim dot on a blue tab may still have slightly more blue than red.
        red_pixels = ((red - green >= 8) & (red - blue >= 6)) | (
            (red - green >= 23) & (red - blue >= -12)
        )
        if np.count_nonzero(red_pixels) >= 8:
            red_tabs.append((label, (left + 80, top + 21, 9, 5)))

    return (selected[0], red_tabs) if len(selected) == 1 else None


def _read_claim_button(context, image):
    button = find_match(context, image, "__DailyTaskRewardsOneClickClaimButton", strict=True)
    if button is None:
        return None
    blue = image[1050:1075, 280:310, 0].mean()
    if blue >= 200:
        return button.box, True
    if blue <= 175:
        return button.box, False
    return None


def _popup_decision(context, image, session):
    if session.started_at is None or not find_match(context, image, "__DailyTaskRewardsRewardConfirmButton"):
        return None
    for mode, node in (
        ("inventory_full", "__DailyTaskRewardsInventoryFullTarget"),
        ("reward", "__DailyTaskRewardsRewardResponseTarget"),
    ):
        match = find_match(context, image, node)
        if match:
            return _decision(mode, match.box, tab=session.last_claim_tab)
    return None


def _route(context, image, session, now):
    if session.started_at is not None and now - session.started_at >= COLLECTION_TIMEOUT_SECONDS:
        return _decision("fail", PAGE_BOX, reason="领奖超时，未确认六个页签的红点全部消失")

    tabs = _read_tabs(image)
    page = tabs and find_match(context, image, "__DailyTaskRewardsPageTitle", strict=True)
    claim = _read_claim_button(context, image) if page else None
    confirm = page and find_match(context, image, "__DailyTaskRewardsRewardConfirmButton", strict=True)
    if claim is None or confirm:
        session.reset_confirmation()
        popup = _popup_decision(context, image, session)
        return popup if popup is not None else _miss("waiting_for_unobstructed_task_page")

    if session.started_at is None:
        session.started_at = now
    selected, red_tabs = tabs
    claim_box, claim_enabled = claim
    if red_tabs or claim_enabled:
        session.closing = False

    if not red_tabs:
        if claim_enabled:
            session.reset_confirmation()
            return _miss("claim_button_still_enabled", selected=selected)
        if not session.observe_confirmation(now, ()):
            return _miss("checking_red_dot_fade", selected=selected)
        close = find_match(context, image, "__DailyTaskRewardsCloseButton", strict=True)
        return _decision("close", close.box) if close else _miss("task_close_button_missing")

    targets = dict(red_tabs)
    if selected in targets and selected not in session.inventory_tabs:
        session.reset_confirmation()
        if claim_enabled:
            return _decision("claim", claim_box, tab=selected)
        return _miss("waiting_for_claim_button", selected=selected)
    for label, box in targets.items():
        if label not in session.inventory_tabs:
            session.reset_confirmation()
            return _decision("select", box, tab=label)
    if not session.observe_confirmation(now, tuple(targets)):
        return _miss("checking_for_other_red_dots", remaining=list(targets))
    return _decision("fail", PAGE_BOX, reason=f"仓库堆叠上限，仍有红点的页签：{'、'.join(targets)}")


@AgentServer.custom_action("DailyTaskRewardsInitialize")
class DailyTaskRewardsInitialize(CustomAction):
    def run(self, context, argv):
        try:
            _SESSIONS[context.tasker.controller.uuid] = RewardSession()
            return True
        except Exception as error:
            print(f"[奖励领取] 初始化失败：{error}", flush=True)
            return False


@AgentServer.custom_recognition("DailyTaskRewardsState")
class DailyTaskRewardsState(CustomRecognition):
    def analyze(self, context, argv):
        try:
            session = _session(context)
            mode = param_mode(argv.custom_recognition_param)
            image = argv.image
            now = time.monotonic()
            if mode == "route":
                if now - session.last_input_at < INPUT_INTERVAL_SECONDS:
                    return _miss("input_rate_limit")
                return _route(context, image, session, now)
            if mode == "finished" and session.closing:
                home = find_match(context, image, "CommonMainReady", strict=True)
                if home:
                    return _decision("finished", home.box)
            if mode == "open" and not session.closing and session.home_open_attempts < HOME_ENTRY_LIMIT:
                if now - session.last_home_open_at >= HOME_ENTRY_RETRY_DELAY:
                    home = find_match(context, image, "__DailyTaskRewardsHomeEntry", strict=True)
                    if home:
                        return _decision("open", home.box)
            return _miss("state_not_matched", mode=mode)
        except Exception as error:
            return _miss("reward_recognition_failed", error=str(error))


@AgentServer.custom_action("DailyTaskRewardsInteract")
class DailyTaskRewardsInteract(CustomAction):
    def run(self, context, argv):
        try:
            session = _session(context)
            best = argv.reco_detail.best_result
            detail = getattr(best, "detail", None)
            if isinstance(detail, str):
                detail = safe_json_loads(detail, {})
            if not isinstance(detail, dict):
                return False
            mode, tab = detail.get("mode"), detail.get("tab")
            if mode == "fail":
                print(f"[奖励领取] {detail.get('reason')}", flush=True)
                return False
            point = box_center(argv.box)
            if point is None or mode not in {"open", "select", "claim", "close", "reward", "inventory_full"}:
                return False
            now = time.monotonic()
            hold_ms = 0
            if mode == "open":
                session.reset_confirmation()
                session.home_open_attempts += 1
                session.last_home_open_at = now
                hold_ms = 120 if session.home_open_attempts > 1 else 0
            elif mode in {"reward", "inventory_full"}:
                key = (tab, mode)
                used = session.popup_closes.get(key, 0)
                if used >= 6:
                    print(f"[奖励领取] {tab or '当前'}页的同类弹窗连续关闭失败。", flush=True)
                    return False
                session.popup_closes[key] = used + 1
                session.closing = False
            session.last_input_at = now
            if not click_point(context, point, hold_ms=hold_ms):
                return False
            if mode == "claim":
                session.last_claim_tab = tab
            elif mode == "inventory_full" and tab:
                if tab not in session.inventory_tabs:
                    print(f"[奖励领取] {tab}页出现仓库堆叠上限，继续处理其他亮红点的页签。", flush=True)
                session.inventory_tabs.add(tab)
            elif mode == "close":
                if not session.closing:
                    print("[奖励领取] 六处持续无红点，关闭任务页并确认主页。", flush=True)
                session.closing = True
            return True
        except Exception as error:
            print(f"[奖励领取] 操作失败：{error}", flush=True)
            return False


@AgentServer.custom_recognition("DailyTaskRewardsInventoryFull")
class DailyTaskRewardsInventoryFull(CustomRecognition):
    def analyze(self, context, argv):
        try:
            text = context.run_recognition("__DailyTaskRewardsInventoryFullText", argv.image)
            if text is None:
                return _miss("inventory_text_unavailable")
            original = " ".join(getattr(item, "text", "") for item in (text.all_results or []))
            joined = re.sub(r"[\W_]+", "", original)
            if not re.search(r"(?:堆叠|堆疊)上限", joined) or not re.search(
                r"可领取|可領取|物品|仓库|倉庫", joined
            ):
                return _miss("inventory_limit_not_found", recognized_text=original)
            button = context.run_recognition("__DailyTaskRewardsPopupConfirmButton", argv.image)
            if button is None or not button.hit:
                return _miss("inventory_confirm_not_found", recognized_text=original)
            return CustomRecognition.AnalyzeResult(
                box=button.box, detail={"kind": "inventory_full", "recognized_text": original}
            )
        except Exception as error:
            return _miss("inventory_popup_recognition_failed", error=str(error))
