"""Locate upgrade controls and keep a bounded ledger without driving page sequences."""

import re
import time
from dataclasses import dataclass, field

from bootstrap import configure_runtime

configure_runtime()

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition
from maa.pipeline import JOCR

from common import ControllerSessions, StableRead, param_mode
from maa_ops import box_center, click_point, find_match, recognition_detail


PREFIX = "__DailyCharacterUpgrade"
PAGE_BOX = (0, 0, 720, 1280)
BONUS_FALLBACK_DELAY = 3.0
UPGRADE_LIMIT = 2
RECEIPT_WAIT = 20.0
SELECTION_WAIT = 8.0


@dataclass
class PotionSelection:
    # One selection per confirmed empty panel, with at most one correction per upgrade.
    selection_sent: bool = False
    clear_sent: bool = False
    deadline: float = 0
    mismatch: StableRead = field(default_factory=StableRead)
    last_read: str = ""

    def reserve(self, mode):
        # Even an uncertain input may have reached the game. Do not replay it.
        self.selection_sent = mode == "select_potion"
        if mode == "clear_selection":
            self.clear_sent = True
        self.deadline = time.monotonic() + SELECTION_WAIT
        self.mismatch.reset()

    def confirm_mismatch(self, current, decision, now):
        # Only the clear candidate observes evidence, never several modes on one frame.
        self.last_read = (
            f"库存={current['stock']}，角色名可读={bool(current['title'])}，"
            f"最左1瓶={current['selected_one']}，其他选中={current['other_selected']}，经验={current['experience']}"
        )
        if decision != "clear_selection":
            self.mismatch.reset()
            return False
        evidence = (current["other_selected"], current["experience"])
        return self.mismatch.observe(evidence, now, seconds=0.3)


@dataclass
class UpgradeSession:
    issued: int = 0
    confirmed: int = 0
    pending: dict | None = None
    filter_reset: bool = False
    prefer_bonus: bool = False
    bonus_ready: bool = False
    bonus_fallback: bool = False
    fallback_attempted: bool = False
    filtered_at: float = 0
    filtered: bool = False
    card_selected: bool = False
    selection: PotionSelection = field(default_factory=PotionSelection)
    handed_off: bool = False
    stopped: str = ""


_SESSIONS = ControllerSessions[UpgradeSession]()


def _session(context):
    # The outer reward entry initializes once. RunTask clones and game retries
    # retain the same controller UUID, so neither can replenish this ledger.
    return _SESSIONS.require(context)


def _find(context, image, name, roi=None):
    return find_match(context, image, PREFIX + name, roi)


def _ocr(context, image, roi, only_rec=True):
    result = context.run_recognition_direct(
        "OCR", JOCR(expected=[], roi=tuple(roi), only_rec=only_rec, threshold=0.3), image
    )
    if result is None:
        raise RuntimeError("角色强化OCR未能启动")
    return " ".join(item.text for item in result.all_results if getattr(item, "text", ""))


def _integer(text):
    value = text.strip().replace("，", ",")
    if not re.fullmatch(r"[0-9]+|[0-9]{1,3}(?:,[0-9]{3})+", value):
        return None
    return int(value.replace(",", ""))


def _panel(context, image):
    # The purple tab background flashes with the character animation. Require
    # the potion plus another fixed control, rather than the whole tab alone.
    return _find(context, image, "LowestPotion") and (
        _find(context, image, "Clear") or _find(context, image, "StrengthenTab")
    )


def _overview(context, image):
    return _find(context, image, "OverviewInfo") and _find(context, image, "OverviewUpgrade")


def _bonus_controls(context, image):
    label = _find(context, image, "BonusLabel")
    if not label:
        return None
    _, y, _, _ = (int(value) for value in label.box)
    row = (245, max(120, y + 8), 230, 120)
    on = _find(context, image, "BonusOn", row)
    off = _find(context, image, "BonusOff", row)
    if bool(on) == bool(off):
        return None
    return on or off, bool(on)


def _start_bonus_fallback(session, reason):
    if not session.prefer_bonus or session.fallback_attempted:
        return False
    session.fallback_attempted = True
    session.bonus_fallback = True
    session.bonus_ready = False
    session.filter_reset = True
    session.filtered = False
    print(f"[领奖前强化] {reason}；重开筛选，保留未满Max并关闭加成筛选。", flush=True)
    return True


def _snapshot(context, image):
    if not _panel(context, image):
        return None
    count_text = _ocr(context, image, (101, 856, 111, 30))
    title = re.sub(r"\W+", "", _ocr(context, image, (14, 122, 560, 58), False))
    preview_text = _ocr(context, image, (265, 906, 220, 32)).replace(" ", "")
    preview = re.search(r"[+＋](\d+)[eE][xX][pP]", preview_text)
    selected = bool(_find(context, image, "SelectedOne", (166, 785, 37, 43)))
    other_selected = any(
        _find(context, image, "SelectedOne", (x, 785, 42, 43)) for x in (305, 449, 590)
    )
    has_preview = bool(preview or "+" in preview_text or "＋" in preview_text or "exp" in preview_text.lower())
    return {
        "stock": _integer(count_text),
        "stock_text": count_text,
        "title": title,
        "experience": int(preview[1]) if preview else None,
        "preview_text": preview_text,
        "selected_one": selected,
        "other_selected": other_selected,
        "empty_selection": not has_preview and not selected and not other_selected,
    }


def _finished(session):
    return session.confirmed >= UPGRADE_LIMIT or bool(session.stopped)


def _settled(session, current):
    if not session.pending or not isinstance(current, dict):
        return False
    before = session.pending["before"]
    return (
        current.get("empty_selection") is True and current.get("title") == before["title"]
        and current.get("stock") == before["stock"] - 1
    )


def _bonus_filter(context, image, session, mode, detail):
    if not _find(context, image, "FilterTitle") or not session.filter_reset:
        return None, detail
    initial_bonus = session.prefer_bonus and not session.fallback_attempted and not session.bonus_ready
    needs_bonus_toggle = session.bonus_fallback or initial_bonus
    if mode == "bonus_confirm":
        button = _find(context, image, "FilterConfirm") if session.bonus_fallback and session.bonus_ready else None
        return (button.box if button else None), detail
    if not needs_bonus_toggle:
        return None, detail
    controls = _bonus_controls(context, image)
    if mode == "bonus_scroll_up":
        return (PAGE_BOX if not controls else None), detail
    if not controls:
        return None, detail
    button, toggle_on = controls
    target_on = not session.bonus_fallback
    detail.update({"toggle_on": toggle_on, "target_on": target_on})
    return button.box, detail


def _level_filter(context, image, session, mode, detail):
    if not _find(context, image, "FilterTitle"):
        return None, detail
    if mode == "reset_filter":
        button = _find(context, image, "FilterReset") if not session.filter_reset else None
        return (button.box if button else None), detail
    if not session.filter_reset:
        return None, detail
    label = _find(context, image, "LevelLabel")
    if mode == "scroll_filter":
        return (PAGE_BOX if not label else None), detail
    if not label:
        return None, detail
    _, y, _, height = (int(value) for value in label.box)
    row = (452, max(130, y - 17), 152, min(height + 34, 80))
    not_max = _find(context, image, "LevelNotMax", row)
    if mode == "confirm_filter":
        button = _find(context, image, "FilterConfirm") if not_max else None
        return (button.box if button else None), detail
    if not not_max and (_find(context, image, "LevelAll", row) or _find(context, image, "LevelMax", row)):
        return row, detail
    return None, detail


def _visible_card_levels(context, image):
    cards = context.run_recognition(PREFIX + "CardLevels", image)
    candidates = []
    for item in cards.filtered_results if cards and cards.hit else []:
        text = getattr(item, "text", "")
        if not re.search(r"[lL][vV]\s*\d{1,3}", text):
            continue
        x, y, width, height = (int(value) for value in item.box)
        if 190 <= x <= 540 and 870 <= y <= 925:
            candidates.append((x, y, height, text))
    return candidates


def _character_page(context, image, session, mode, detail):
    star = _find(context, image, "FavoriteStar")
    if mode == "open_filter" and (not session.filtered or session.bonus_fallback):
        # The empty result page has no card or selected-character star, but
        # the right-side filter arrow remains. Reopen the panel on the same
        # page instead of navigating home and trying to reconstruct it.
        if session.bonus_fallback and _find(context, image, "EmptyFilter"):
            entry = _find(context, image, "FilterEntry")
            if entry:
                detail["navigation"] = "empty_filter_reopen"
                return entry.box, detail
            detail["reason"] = "empty_filter_entry_not_found"
            return None, detail
        if not _overview(context, image):
            return None, detail
        if _find(context, image, "FilterTitle"):
            return None, detail
        if star:
            x, y, width, height = (int(value) for value in star.box)
            return (x + width + 17, y - 1, 110, height + 2), detail
    if mode == "select_card" and session.filtered and not session.card_selected:
        # Never read cards through an open filter. The empty-result phrase
        # is a positive signal and does not rely on OCR guessing from a
        # blank character area.
        if _find(context, image, "FilterTitle"):
            return None, detail
        if session.prefer_bonus and _find(context, image, "EmptyFilter"):
            _start_bonus_fallback(session, "识别到“当前筛选条件没有任何对应持有角色”")
            return None, detail
        if not star and not _overview(context, image):
            return None, detail
        candidates = _visible_card_levels(context, image)
        if candidates:
            x, y, height, text = min(candidates)
            detail["card_level_text"] = text
            return (x - 5, y + height - 322, 110, 322), detail
        if (
            session.prefer_bonus and session.filtered_at > 0
            and time.monotonic() - session.filtered_at >= BONUS_FALLBACK_DELAY
        ):
            _start_bonus_fallback(session, "加成角色与未满Max双重筛选约3秒未找到完整角色卡")
    if not _overview(context, image):
        return None, detail
    if mode == "open_upgrade" and session.card_selected:
        button = _find(context, image, "OverviewUpgrade")
        return (button.box if button else None), detail
    return None, detail


def _foreign_page_exit(context, image, detail):
    # A missed page marker does not establish that we left the upgrade
    # flow. Only navigate home from a positively identified foreign page.
    if any(_find(context, image, name) for name in (
        "LowestPotion", "StrengthenTab", "Clear", "OverviewInfo", "OverviewUpgrade", "FilterTitle"
    )):
        return None, detail
    button = _find(context, image, "Castle")
    if not button:
        return None, detail
    for node in (
        "DailyShopAlreadyInShop", "__DailyTaskRewardsPageTitle",
        "__DailyAlchemyOrdersTitle", "__DailyRecruitmentOverviewTitle"
    ):
        page = context.run_recognition(node, image)
        if page and page.hit:
            detail["foreign_page"] = node
            return button.box, detail
    detail["reason"] = "当前页面尚未确认，继续识别；超时后交给通用恢复"
    return None, detail


def _potion_decision(selection, current):
    stock = current["stock"]
    if stock == 0:
        return "no_stock"
    if stock is None or not current["title"]:
        return None
    if current["empty_selection"]:
        # A delayed preview is not permission to add another bottle.
        return None if selection.selection_sent else "select_potion"
    experience = current["experience"]
    if current["other_selected"] or (experience is not None and experience > 200):
        return None if selection.clear_sent else "clear_selection"
    if selection.selection_sent and current["selected_one"] and experience == 200:
        return "submit"
    return None


def _potion_panel(context, image, session, mode, detail):
    if mode == "leave_unselected_panel":
        button = _find(context, image, "Castle") if not session.card_selected and _panel(context, image) else None
        return (button.box if button else None), detail
    if not session.card_selected:
        return None, detail
    selection = session.selection
    if mode == "select_potion" and selection.selection_sent:
        return None, detail
    if mode == "submit" and (not selection.selection_sent or session.issued >= UPGRADE_LIMIT):
        return None, detail
    current = _snapshot(context, image)
    if not current:
        selection.mismatch.reset()
        return None, detail
    detail["snapshot"] = current
    now = time.monotonic()
    if not selection.deadline:
        selection.deadline = now + SELECTION_WAIT
    if now >= selection.deadline:
        return None, detail
    decision = _potion_decision(selection, current)
    if mode == "clear_selection":
        if not selection.confirm_mismatch(current, decision, now):
            return None, detail
    elif decision != mode:
        return None, detail
    if mode == "no_stock":
        return PAGE_BOX, detail
    target = {"select_potion": "LowestPotion", "clear_selection": "Clear", "submit": "Submit"}[mode]
    button = _find(context, image, target)
    return (button.box if button else None), detail


# Keep the pending/finished gate above every operation that could alter a filter,
# select a card or consume a potion. The same route serves observation and recheck.
_ACTIVE_ROUTES = {
    **dict.fromkeys(("bonus_filter", "bonus_scroll_up", "bonus_confirm"), _bonus_filter),
    **dict.fromkeys(("reset_filter", "confirm_filter", "cycle_filter", "scroll_filter"), _level_filter),
    **dict.fromkeys(("open_filter", "select_card", "open_upgrade"), _character_page),
    **dict.fromkeys(("clear_selection", "select_potion", "submit", "no_stock", "leave_unselected_panel"), _potion_panel),
}


def _locate(context, image, session, mode):
    detail = {"mode": mode, "issued": session.issued, "confirmed": session.confirmed, "reason": session.stopped}
    if mode == "both_confirmed":
        return (PAGE_BOX if session.confirmed == UPGRADE_LIMIT else None), detail
    if mode == "needed":
        return (PAGE_BOX if not session.handed_off else None), detail
    if mode == "pending_expired":
        expired = session.pending and time.monotonic() - session.pending["time"] >= RECEIPT_WAIT
        return (PAGE_BOX if expired else None), detail
    if mode == "pending_wait":
        return (PAGE_BOX if session.pending else None), detail
    if mode == "settled":
        if session.pending:
            current = _snapshot(context, image)
            detail["snapshot"] = current
            if _settled(session, current):
                return PAGE_BOX, detail
        return None, detail
    if mode == "handoff":
        result = context.run_recognition("GameMainReady", image) if _finished(session) else None
        return (result.box if result and result.hit else None), detail
    if mode == "return_home":
        result = _find(context, image, "Castle") if _finished(session) else None
        return (result.box if result else None), detail
    if mode == "close_filter":
        result = _find(context, image, "FilterClose") if _finished(session) and _find(context, image, "FilterTitle") else None
        return (result.box if result else None), detail
    if mode == "return_back":
        result = context.run_recognition("TkfmRecoveryBackButtonTarget", image) if _finished(session) else None
        return (result.box if result and result.hit else None), detail
    if session.pending or _finished(session):
        return None, detail

    if mode == "selection_expired":
        deadline = session.selection.deadline
        return (PAGE_BOX if deadline and time.monotonic() >= deadline else None), detail
    if mode == "selection_wait":
        return (PAGE_BOX if session.selection.deadline else None), detail

    route = _ACTIVE_ROUTES.get(mode)
    if route is not None:
        return route(context, image, session, mode, detail)
    if mode == "open_characters":
        ready = context.run_recognition("GameMainReady", image)
        button = _find(context, image, "CharacterTab") if ready and ready.hit else None
        return (button.box if button else None), detail
    if mode == "restart_home":
        return _foreign_page_exit(context, image, detail)
    raise ValueError("未知角色强化识别模式：" + str(mode))


@AgentServer.custom_recognition("DailyCharacterUpgradeState")
class DailyCharacterUpgradeState(CustomRecognition):
    def analyze(self, context, argv):
        try:
            box, detail = _locate(context, argv.image, _session(context), param_mode(argv.custom_recognition_param))
            return CustomRecognition.AnalyzeResult(box=box, detail=detail)
        except Exception as error:
            return CustomRecognition.AnalyzeResult(box=None, detail={"reason": "upgrade_recognition_error", "error": str(error)})


@AgentServer.custom_action("DailyCharacterUpgradeInitialize")
class DailyCharacterUpgradeInitialize(CustomAction):
    def run(self, context, argv):
        try:
            config = context.get_node_data("DailyCharacterUpgradeConfigPreferBonus") or {}
            attach = config.get("attach") if isinstance(config, dict) else {}
            prefer_bonus = isinstance(attach, dict) and attach.get("prefer_bonus") is True
            _SESSIONS.start(context, UpgradeSession(prefer_bonus=prefer_bonus))
            print("[领奖前强化] 本轮最多强化两次，每次只用最左侧最低级药水1瓶；完成后继续原领奖流程。", flush=True)
            if prefer_bonus:
                print("[领奖前强化] 优先加成角色已开启：先筛选“仅显示加成角色 + 未满Max”；无角色时保留未满Max并关闭加成筛选。", flush=True)
            return True
        except Exception as error:
            print(f"[领奖前强化] 初始化失败：{error}", flush=True)
            return False


def _confirm_upgrade(session, detail):
    # A receipt belongs to the frame and submission that produced it. A newer
    # animation frame cannot replace it, and a duplicate callback cannot settle twice.
    if not (
        detail and detail.get("mode") == "settled"
        and detail.get("issued") == session.issued and detail.get("confirmed") == session.confirmed
        and _settled(session, detail.get("snapshot"))
    ):
        return False
    session.confirmed += 1
    session.pending = None
    session.selection = PotionSelection()
    print(f"[领奖前强化] 已确认第{session.confirmed}/{UPGRADE_LIMIT}次：最低级药水减少1瓶，选择已清空。", flush=True)
    return True


def _after_upgrade_click(session, mode, detail):
    if mode == "reset_filter":
        session.filter_reset = True
        session.filtered = False
        session.bonus_ready = False
        session.filtered_at = 0
    elif mode == "confirm_filter":
        session.filtered = True
        session.filtered_at = time.monotonic()
        if session.prefer_bonus:
            print("[领奖前强化] 已应用“仅显示加成角色 + 未满Max”筛选。", flush=True)
    elif mode == "bonus_filter":
        session.bonus_ready = True
        state = "开启" if detail.get("target_on") else "关闭"
        print(f"[领奖前强化] 已{state}加成角色筛选。", flush=True)
    elif mode == "bonus_confirm":
        session.filtered = True
        session.bonus_fallback = False
        session.filtered_at = time.monotonic()
        print("[领奖前强化] 已关闭加成角色筛选并确认，保留未满Max。", flush=True)
    elif mode == "select_card":
        session.card_selected = True
        print(f"[领奖前强化] 已定位完整角色卡：{detail['card_level_text']}，准备进入升级。", flush=True)
    elif mode == "open_characters":
        # A game restart or external navigation can discard the filter.
        # Rebuild navigation permission while keeping consumption limits.
        # During an empty-filter fallback, preserve the pending bonus-off
        # stage and the existing filter-reset permission so re-entry does
        # not switch the bonus condition back on.
        session.filter_reset = bool(session.bonus_fallback)
        session.filtered = False
        session.bonus_ready = False
        if not session.bonus_fallback:
            session.fallback_attempted = False
        session.filtered_at = 0
        session.card_selected = False


def _upgrade_input(context, session, mode, box, detail):
    if mode == "bonus_filter" and detail.get("toggle_on") == detail.get("target_on"):
        session.bonus_ready = True
        state = "开启" if detail.get("target_on") else "关闭"
        print(f"[领奖前强化] 加成角色筛选已为{state}状态，无需重复点击。", flush=True)
        return True
    point = box_center(box)
    if point is None or context.tasker.stopping:
        return False
    if mode == "submit":
        if session.pending or session.issued >= UPGRADE_LIMIT:
            return False
        # A failed or uncertain input must not grant a replacement submission.
        session.issued += 1
        session.pending = {"before": detail["snapshot"], "time": time.monotonic()}
        print(f"[领奖前强化] 第{session.issued}/{UPGRADE_LIMIT}次提交：{detail['snapshot']['title']}，最低级药水1瓶，+200exp；等待实际扣除。", flush=True)
    elif mode in {"select_potion", "clear_selection"}:
        session.selection.reserve(mode)
        action = "选择最低级药水1瓶" if mode == "select_potion" else f"连续识别到错选，执行一次解除：{session.selection.last_read}"
        print(f"[领奖前强化] 第{session.confirmed + 1}/{UPGRADE_LIMIT}次：{action}，等待画面确认。", flush=True)
    if not click_point(context, point):
        return False
    _after_upgrade_click(session, mode, detail)
    return True


@AgentServer.custom_action("DailyCharacterUpgradeAction")
class DailyCharacterUpgradeAction(CustomAction):
    def run(self, context, argv):
        try:
            session = _session(context)
            mode = param_mode(argv.custom_action_param)
            if mode in {"skip", "pending_expired"}:
                if session.pending:
                    session.stopped = "强化提交响应未能确认，保留已提交额度并停止补点"
                elif session.selection.deadline:
                    session.stopped = f"药水选择未能确认，停止补点：{session.selection.last_read}"
                else:
                    session.stopped = "未找到可用的未满级角色、最低级药水或可靠页面"
                session.pending = None
                print(f"[领奖前强化] {session.stopped}；已确认{session.confirmed}/2次，继续原领奖。", flush=True)
                return True
            if mode == "settled":
                return _confirm_upgrade(session, recognition_detail(argv))
            image = context.tasker.controller.cached_image
            if image is None:
                return False
            box, detail = _locate(context, image, session, mode)
            if box is None:
                return False
            if mode == "handoff":
                session.handed_off = True
                print(f"[领奖前强化] 已回主页，确认强化{session.confirmed}/2次，开始原有奖励领取。", flush=True)
                return True
            if mode == "no_stock":
                session.stopped = "最左侧最低级药水已用尽，不替换高级药水"
                print(f"[领奖前强化] {session.stopped}，继续原领奖。", flush=True)
                return True
            return _upgrade_input(context, session, mode, box, detail)
        except Exception as error:
            print(f"[领奖前强化] 动作失败：{error}", flush=True)
            return False
