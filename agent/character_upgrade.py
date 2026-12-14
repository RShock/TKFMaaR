"""Locate upgrade controls and keep a bounded ledger without driving page sequences."""

import re
import time
from dataclasses import dataclass

from bootstrap import configure_runtime

configure_runtime()

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition
from maa.pipeline import JOCR

from common import param_mode, safe_json_loads
from maa_ops import box_center, click_point, find_match


PREFIX = "__DailyCharacterUpgrade"
PAGE_BOX = (0, 0, 720, 1280)
BONUS_FALLBACK_DELAY = 3.0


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
    panel_cleared: bool = False
    handed_off: bool = False
    stopped: str = ""
    last_selection: float = 0


_SESSIONS: dict[str, UpgradeSession] = {}


def _session(context):
    # The outer reward entry initializes once. RunTask clones and game retries
    # retain the same controller UUID, so neither can replenish this ledger.
    return _SESSIONS[context.tasker.controller.uuid]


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
    return session.confirmed >= 2 or bool(session.stopped)


def _settled(session, current):
    if not session.pending or not isinstance(current, dict):
        return False
    before = session.pending["before"]
    return (
        current.get("empty_selection") is True and current.get("title") == before["title"]
        and current.get("stock") == before["stock"] - 1
    )


def _locate(context, image, session, mode):
    detail = {"mode": mode, "issued": session.issued, "confirmed": session.confirmed, "reason": session.stopped}
    if mode == "needed":
        return (PAGE_BOX if not session.handed_off else None), detail
    if mode == "pending_expired":
        expired = session.pending and time.monotonic() - session.pending["time"] >= 20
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

    if mode in {"bonus_filter", "bonus_scroll_up", "bonus_confirm"}:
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

    if mode in {"reset_filter", "confirm_filter", "cycle_filter", "scroll_filter"}:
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

    if mode in {"open_filter", "select_card", "open_upgrade"}:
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
            cards = context.run_recognition(PREFIX + "CardLevels", image)
            candidates = []
            for item in cards.filtered_results if cards and cards.hit else []:
                text = getattr(item, "text", "")
                if not re.search(r"[lL][vV]\s*\d{1,3}", text):
                    continue
                x, y, width, height = (int(value) for value in item.box)
                if 190 <= x <= 540 and 870 <= y <= 925:
                    candidates.append((x, y, height, text))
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

    if mode == "open_characters":
        ready = context.run_recognition("GameMainReady", image)
        button = _find(context, image, "CharacterTab") if ready and ready.hit else None
        return (button.box if button else None), detail

    if mode == "restart_home":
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

    if mode in {"clear_selection", "select_potion", "submit", "no_stock", "leave_unselected_panel"}:
        current = _snapshot(context, image)
        detail["snapshot"] = current
        if not current:
            return None, detail
        if mode == "leave_unselected_panel":
            button = _find(context, image, "Castle") if not session.card_selected else None
            return (button.box if button else None), detail
        if not session.card_selected:
            return None, detail
        if mode == "no_stock":
            return (PAGE_BOX if current["stock"] == 0 else None), detail
        approved = (
            current["selected_one"] and not current["other_selected"]
            and current["experience"] == 200 and current["stock"] is not None
            and current["stock"] > 0 and bool(current["title"])
        )
        if mode == "clear_selection":
            clear = not session.panel_cleared or (not current["empty_selection"] and not approved)
            button = _find(context, image, "Clear") if clear else None
            return (button.box if button else None), detail
        if mode == "select_potion":
            allowed = (
                session.panel_cleared and current["empty_selection"] and bool(current["title"])
                and current["stock"] is not None and current["stock"] > 0
                and time.monotonic() - session.last_selection >= 2
            )
            button = _find(context, image, "LowestPotion") if allowed else None
            return (button.box if button else None), detail
        if mode == "submit" and approved and session.issued < 2:
            button = _find(context, image, "Submit")
            return (button.box if button else None), detail
        return None, detail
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
            _SESSIONS[context.tasker.controller.uuid] = UpgradeSession(prefer_bonus=prefer_bonus)
            print("[领奖前强化] 本轮最多强化两次，每次只用最左侧最低级药水1瓶；完成后继续原领奖流程。", flush=True)
            if prefer_bonus:
                print("[领奖前强化] 优先加成角色已开启：先筛选“仅显示加成角色 + 未满Max”；无角色时保留未满Max并关闭加成筛选。", flush=True)
            return True
        except Exception as error:
            print(f"[领奖前强化] 初始化失败：{error}", flush=True)
            return False


@AgentServer.custom_action("DailyCharacterUpgradeAction")
class DailyCharacterUpgradeAction(CustomAction):
    def run(self, context, argv):
        try:
            session = _session(context)
            mode = param_mode(argv.custom_action_param)
            if mode in {"skip", "pending_expired"}:
                session.stopped = ("强化提交响应未能确认，保留已提交额度并停止补点" if session.pending
                                   else "未找到可用的未满级角色、最低级药水或可靠页面")
                session.pending = None
                print(f"[领奖前强化] {session.stopped}；已确认{session.confirmed}/2次，继续原领奖。", flush=True)
                return True
            if mode == "settled":
                # This is a read-only receipt, not a click. Re-OCRing the controller's
                # latest frame can lose a valid receipt during the level-up animation.
                detail = getattr(argv.reco_detail.best_result, "detail", None)
                if isinstance(detail, str):
                    detail = safe_json_loads(detail, {})
                if not (
                    isinstance(detail, dict) and detail.get("mode") == mode
                    and detail.get("issued") == session.issued and detail.get("confirmed") == session.confirmed
                    and _settled(session, detail.get("snapshot"))
                ):
                    return False
                session.confirmed += 1
                session.pending = None
                session.panel_cleared = True
                print(f"[领奖前强化] 已确认第{session.confirmed}/2次：最低级药水减少1瓶，选择已清空。", flush=True)
                return True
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
            if mode == "submit":
                # Reserve before input. An uncertain response is never retried as a new
                # transaction, including after a game restart or navigation recovery.
                session.issued += 1
                session.pending = {"before": detail["snapshot"], "time": time.monotonic()}
                print(f"[领奖前强化] 第{session.issued}/2次提交：{detail['snapshot']['title']}，最低级药水1瓶，+200exp；等待实际扣除。", flush=True)
            if mode == "select_potion":
                session.last_selection = time.monotonic()
            if mode == "bonus_filter" and detail.get("toggle_on") == detail.get("target_on"):
                session.bonus_ready = True
                state = "开启" if detail.get("target_on") else "关闭"
                print(f"[领奖前强化] 加成角色筛选已为{state}状态，无需重复点击。", flush=True)
                return True
            # A nested Custom action created by run_action has no recognition ID.
            # Send the recognized center to native Click instead of invoking a
            # second Python callback that the SDK rejects with reco_id=0.
            point = box_center(box)
            if point is None or not click_point(context, point):
                return False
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
            elif mode == "clear_selection":
                session.panel_cleared = True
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
                session.panel_cleared = False
            return True
        except Exception as error:
            print(f"[领奖前强化] 动作失败：{error}", flush=True)
            return False
