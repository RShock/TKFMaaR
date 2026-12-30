"""Recognize interruptions and bound login recovery independently of popups."""

import time

from bootstrap import configure_runtime

configure_runtime()

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition
import numpy as np

from common import ControllerSessions, param_dict, param_mode
from interaction import ClickRecognitionCenter
from maa_ops import android_back, box_center, capture_frame, check_frame, click_point
from recovery_policy import (
    COMMON_RECOVERY_LIMIT, LOGIN_RECOVERY_LIMIT, LOGIN_RECOVERY_SECONDS, NO_RECOVERY_TARGET,
    RESOURCE_WAIT_SECONDS, LoadFrame, LoadingWindow, LoginRecovery, RecoveryBudget,
)


COMMON_RECOVERY_ANCHOR = "TkfmCommonRecoveryState"
MONTHLY_TARGET = "TkfmRecoveryMonthlyCardTarget"
MONTHLY_LIMIT = 3
_LOGINS = ControllerSessions[LoginRecovery]()
LOADING_POLL_SECONDS = 0.25
LOADING_STRIP = (200, 1212, 320, 28)
LOADING_GLYPHS = (
    ("__CommonLoadingGlyphs", "loading"),
    ("__CommonConnectingGlyphs", "connecting"),
)


def loading_state(context, image, *, strict=False):
    if image is None or image.ndim != 3 or image.shape[2] < 3 or not image.size:
        return None

    # Sample across the whole frame. A bright or dark panel on its own is insufficient.
    pixels = image[::16, ::16, :3]
    if np.mean(pixels.max(axis=2) <= 28) >= 0.94:
        return "black", (0, 0, image.shape[1], image.shape[0])
    if np.mean(pixels.min(axis=2) >= 240) >= 0.94:
        return "white", (0, 0, image.shape[1], image.shape[0])

    x, y, width, height = LOADING_STRIP
    if image.shape[0] < y + height or image.shape[1] < x + width:
        return None
    strip = image[y:y + height, x:x + width, :3]
    darkest = strip.min(axis=2)
    lightest = strip.max(axis=2)
    bright = (darkest >= 185) & (lightest - darkest <= 50)
    # Select light, near-neutral strokes before matching. The templates mask out
    # the space between glyphs and weight only the outline next to each stroke.
    mask = np.repeat((bright.astype(np.uint8) * 255)[..., None], 3, axis=2)
    for node, state in LOADING_GLYPHS:
        result = context.run_recognition(node, mask)
        if result is None and strict:
            raise RuntimeError(f"加载字形识别未能启动：{node}")
        if result is not None and result.hit:
            left, top, w, h = result.box
            return state, (x + left, y + top, w, h)
    return None


@AgentServer.custom_recognition("TkfmLoadingState")
class TkfmLoadingState(CustomRecognition):
    def analyze(self, context, argv):
        try:
            state = loading_state(context, argv.image)
            if state is not None:
                return CustomRecognition.AnalyzeResult(box=state[1], detail={"state": state[0]})
            return CustomRecognition.AnalyzeResult(box=None, detail={"state": "not_loading"})
        except Exception as error:
            return CustomRecognition.AnalyzeResult(box=None, detail={"reason": "loading_recognition_error", "error": str(error)})


def _load_frame(context, image):
    if image is None or image.ndim != 3 or image.shape[2] < 3:
        return LoadFrame.UNKNOWN
    # Resource text can outlive the loading glyphs, or appear just as they vanish.
    # This extra check is scoped to an already active wait, never the general scan.
    resource = context.run_recognition("GameWaitResourceCheck", image)
    if resource is None:
        return LoadFrame.UNKNOWN
    if resource.hit:
        return LoadFrame.RESOURCE
    if loading_state(context, image, strict=True) is not None:
        return LoadFrame.LOADING
    return LoadFrame.CLEAR


def _loading_window(context, mode):
    started = time.monotonic()
    if mode in ("login", "login_resource_check"):
        login = _LOGINS.require(context)
        if not login.active(started):
            raise RuntimeError("登录接管时限未初始化或已结束")
        return LoadingWindow(started, login_deadline=login.deadline)
    return LoadingWindow(started, extended=mode == "resource_check")


@AgentServer.custom_action("TkfmWaitForLoading")
class TkfmWaitForLoading(CustomAction):
    def run(self, context, argv):
        try:
            window = _loading_window(context, param_mode(argv.custom_action_param))
            while not context.tasker.stopping and time.monotonic() < window.deadline:
                image = capture_frame(context)
                if context.tasker.stopping or time.monotonic() >= window.deadline:
                    break
                frame = _load_frame(context, image)
                extended = window.extended
                if window.cleared(frame, time.monotonic()):
                    return not context.tasker.stopping
                if not extended and window.extended:
                    print(f"[异常恢复] 检测到资源下载或检查，等待上限延长至 {RESOURCE_WAIT_SECONDS} 秒。", flush=True)
                delay = min(LOADING_POLL_SECONDS, window.deadline - time.monotonic())
                if delay > 0 and not context.tasker.stopping:
                    time.sleep(delay)
            if not context.tasker.stopping:
                print("[异常恢复] 加载等待已达上限，进入故障处理。", flush=True)
            return False
        except Exception as error:
            print(f"[异常恢复] 加载等待失败：{error}", flush=True)
            return False


def recovered_recruitment_pending(context, pending):
    login = _LOGINS.get(context)
    return login is not None and login.confirms(pending)


def clear_recovered_recruitment_pending(context):
    login = _LOGINS.get(context)
    if login is not None:
        login.pending = None


@AgentServer.custom_recognition("TkfmRecoveryLoginState")
class TkfmRecoveryLoginState(CustomRecognition):
    def analyze(self, context, argv):
        mode = None
        try:
            mode = param_mode(argv.custom_recognition_param)
            used = context.get_hit_count("TkfmRecoveryLoginBegin")
            login = _LOGINS.get(context)
            now = time.monotonic()
            active = login is not None and login.active(now)
            if mode == "available":
                hit = used < LOGIN_RECOVERY_LIMIT
            elif mode == "expired":
                # Missing initialization must fail closed inside a login subtask.
                hit = not active
            elif mode == "active":
                hit = active
            else:
                return CustomRecognition.AnalyzeResult(box=None, detail={"reason": "invalid_login_mode"})
            return CustomRecognition.AnalyzeResult(
                box=(0, 0, 720, 1280) if hit else None,
                detail={"mode": mode, "attempts": used, "limit": LOGIN_RECOVERY_LIMIT,
                        "remaining_seconds": login.deadline - now if active else 0},
            )
        except Exception as error:
            return CustomRecognition.AnalyzeResult(
                box=(0, 0, 720, 1280) if mode == "expired" else None,
                detail={"reason": "login_state_error", "error": str(error)},
            )


@AgentServer.custom_action("TkfmRecoveryLoginBookkeeping")
class TkfmRecoveryLoginBookkeeping(CustomAction):
    def run(self, context, argv):
        try:
            mode = param_mode(argv.custom_action_param)
            if mode == "begin":
                # Recognition runs before the native hit increment. The action
                # sees the current attempt already counted, including the last one.
                attempt = context.get_hit_count("TkfmRecoveryLoginBegin")
                if not 1 <= attempt <= LOGIN_RECOVERY_LIMIT:
                    return False
                _LOGINS.start(context, LoginRecovery(
                    deadline=time.monotonic() + LOGIN_RECOVERY_SECONDS,
                    pending=context.get_anchor("TkfmRecruitmentPending"),
                ))
                print(f"[异常恢复] 接管登录，第{attempt}/{LOGIN_RECOVERY_LIMIT}次，"
                      f"本次最多{LOGIN_RECOVERY_SECONDS}秒；保留当前任务及资源账目。", flush=True)
                return True
            if mode in ("finish", "finish_member"):
                login = _LOGINS.require(context)
                if not login.finish(time.monotonic(), member=mode == "finish_member"):
                    return False
                print("[异常恢复] 已确认无遮挡主页，登录恢复完成；交回中断任务继续，回主页不代表任务完成。", flush=True)
                return True
            return False
        except Exception as error:
            print(f"[异常恢复] 登录恢复账目处理失败：{error}", flush=True)
            return False


@AgentServer.custom_recognition("TkfmRecoveryWebPageUnavailable")
class TkfmRecoveryWebPageUnavailable(CustomRecognition):
    """Require a solid white square before OCR on the same controller frame."""

    def analyze(self, context, argv):
        try:
            image = argv.image
            if image is None or image.ndim != 3 or image.shape[2] < 3:
                return self._miss("invalid_image")
            size = 64
            if min(image.shape[:2]) < size:
                return self._miss("image_too_small")
            white = np.all(image[:, :, :3] == 255, axis=2)
            if np.count_nonzero(white) < size * size:
                return self._miss("no_solid_white_square")
            # Integral sums check every contiguous square, rather than counting
            # scattered white pixels or checking only a grid of sample points.
            integral = np.pad(white, ((1, 0), (1, 0))).cumsum(axis=0, dtype=np.int32).cumsum(
                axis=1, dtype=np.int32
            )
            squares = (
                integral[size:, size:]
                - integral[:-size, size:]
                - integral[size:, :-size]
                + integral[:-size, :-size]
            ) == size * size
            if not squares.any():
                return self._miss("no_solid_white_square")
            y, x = np.unravel_index(squares.argmax(), squares.shape)
            white_box = [int(x), int(y), size, size]
            result = context.run_recognition("TkfmRecoveryWebPageUnavailableText", image)
            if result is None or not result.hit:
                return self._miss("web_error_text_not_found", white_box)
            return CustomRecognition.AnalyzeResult(
                box=result.box,
                detail={
                    "white_box": white_box,
                    "expected_text": "网页无法打开",
                    "recognized_text": [getattr(item, "text", "") for item in (result.all_results or [])],
                    "recovery": "restart_game",
                },
            )
        except Exception as error:
            return CustomRecognition.AnalyzeResult(
                box=None, detail={"reason": "web_error_recognition_failed", "error": str(error)}
            )

    @staticmethod
    def _miss(reason, white_box=None):
        return CustomRecognition.AnalyzeResult(box=None, detail={"reason": reason, "white_box": white_box})


def _monthly_hits(context):
    return context.get_hit_count("TkfmRecoverySignIn") + context.get_hit_count("GameCloseSignIn")


@AgentServer.custom_recognition("TkfmRecoveryPopup")
class TkfmRecoveryPopup(CustomRecognition):
    def analyze(self, context, argv):
        try:
            target = (param_dict(argv.custom_recognition_param) or {}).get("target")
            if target not in (
                "TkfmRecoveryReturnTitleTarget",
                "GameCloseGift",
                "GameCloseAnnouncement",
                "GameCloseEventSignIn",
                MONTHLY_TARGET,
                "TkfmRecoveryBackButtonTarget",
            ):
                return self._miss("invalid_popup_target")
            if target == MONTHLY_TARGET and _monthly_hits(context) >= MONTHLY_LIMIT:
                return self._miss("monthly_card_attempts_exhausted")

            result = context.run_recognition(target, argv.image)
            if result is None or not result.hit:
                return self._miss("popup_not_found" if result is not None else "capture_or_recognition_failed")
            # A dimmed STEP page can still match the generic back arrow under the modal.
            if target == "TkfmRecoveryBackButtonTarget":
                if not check_frame(context, argv.image, absent=("__GameSignInTouchScreen",)).passed:
                    return self._miss("reward_covers_back")
                gift = context.run_recognition("__GameGiftPage", argv.image)
                if gift is None:
                    return self._miss("capture_or_recognition_failed")
                if gift.hit and not check_frame(
                    context, argv.image, absent=("TkfmRecoverySessionExpiredTitle", "TkfmRecoverySessionExpiredButton")
                ).passed:
                    return self._miss("gift_prompt_covers_back")
            return CustomRecognition.AnalyzeResult(box=result.box, detail={"popup": target})
        except Exception as error:
            return CustomRecognition.AnalyzeResult(
                box=None, detail={"reason": "popup_recognition_error", "error": str(error)}
            )

    @staticmethod
    def _miss(reason):
        return CustomRecognition.AnalyzeResult(box=None, detail={"reason": reason})


def _recovery_state(context):
    return RecoveryBudget.parse(context.get_anchor(COMMON_RECOVERY_ANCHOR))


@AgentServer.custom_recognition("TkfmRecoveryCanReobserve")
class TkfmRecoveryCanReobserve(CustomRecognition):
    def analyze(self, context, argv):
        try:
            budget = _recovery_state(context)
            allowed = not context.tasker.stopping and budget.can_reobserve
            return CustomRecognition.AnalyzeResult(box=[0, 0, 1, 1] if allowed else None, detail={"used": budget.used})
        except Exception as error:
            return CustomRecognition.AnalyzeResult(box=None, detail={"reason": str(error)})


def _record_recovery(context, target, mode, entry):
    current = _recovery_state(context)
    updated = current.advance(target, mode)
    if updated is None:
        print(f"[异常恢复] {target}：无进展次数已达 {current.used}/{COMMON_RECOVERY_LIMIT}，停止{mode}。", flush=True)
        return False
    if not context.set_anchor(COMMON_RECOVERY_ANCHOR, updated.encode()):
        return False
    if updated.used != current.used:
        print(f"[异常恢复] {entry} / {mode} / {target}：无进展次数 {updated.used}/{COMMON_RECOVERY_LIMIT}。", flush=True)
    return True


@AgentServer.custom_action("TkfmSignInClick")
class TkfmSignInClick(CustomAction):
    # Recheck the visual target, not the outer node: Maa has already counted this hit.
    TARGETS = {
        "GameCloseSignIn": MONTHLY_TARGET,
        "TkfmRecoverySignIn": MONTHLY_TARGET,
        "TkfmRecoveryLoginMonthlyCard": MONTHLY_TARGET,
        "GameCloseEventSignIn": "GameCloseEventSignIn",
        "TkfmRecoveryEventSignIn": "GameCloseEventSignIn",
        "TkfmRecoveryLoginEventSignIn": "GameCloseEventSignIn",
        "GameLoginWaitTapScreen": "__GameSignInTouchScreen",
    }

    def run(self, context, argv):
        try:
            node = argv.node_name
            target = self.TARGETS[node]
            child = node in ("TkfmRecoveryLoginMonthlyCard", "TkfmRecoveryLoginEventSignIn")
            login = _LOGINS.require(context) if child else None
            if target == MONTHLY_TARGET:
                if login is not None:
                    login.monthly_attempts += 1
                    attempt = login.monthly_attempts
                else:
                    attempt = _monthly_hits(context)
                if not 1 <= attempt <= MONTHLY_LIMIT:
                    return False
                suffix = "，本轮额度已用尽，不再补点" if attempt == MONTHLY_LIMIT else ""
                print(f"[月卡签到] {node} 第 {attempt}/{MONTHLY_LIMIT} 次尝试{suffix}。", flush=True)

            image = capture_frame(context)
            if image is None:
                return False
            absent = () if target == MONTHLY_TARGET else ("TkfmRecoveryMonthlyCardTitle",)
            fresh = check_frame(context, image, required=(target,), absent=absent)
            if not fresh.passed:
                if fresh.reason == "recognition_unavailable":
                    return False
                print(f"[签到] {node} 复核时画面已变化，跳过点击并重新识别。", flush=True)
                return True
            point = box_center(fresh.box)
            if point is None or (login is not None and not login.active(time.monotonic())):
                return False
            if not child and node != "GameCloseEventSignIn":
                if not _record_recovery(context, target, "click", argv.task_detail.entry):
                    return False
            sent = click_point(context, point)
            print(f"[签到] {node} 点击 {point}，输入返回{'成功' if sent else '失败'}。", flush=True)
            return sent
        except Exception as error:
            print(f"[签到] {argv.node_name} 复核或点击失败：{error}", flush=True)
            return False


@AgentServer.custom_action("TkfmRecoveryCommonAction")
class TkfmRecoveryCommonAction(CustomAction):
    def run(self, context, argv):
        try:
            param = param_dict(argv.custom_action_param) or {}
            mode = param.get("mode")
            if mode == "reset":
                return context.set_anchor(COMMON_RECOVERY_ANCHOR, RecoveryBudget().encode())
            if mode not in ("click", "system_back", "reobserve", "unhandled") or context.tasker.stopping:
                return False
            target = param.get("target") if mode == "click" else NO_RECOVERY_TARGET
            if not isinstance(target, str) or not target:
                return False
            if not _record_recovery(context, target, mode, argv.task_detail.entry):
                return False
            if mode == "click":
                return ClickRecognitionCenter().run(context, argv)
            if mode == "system_back":
                return android_back(context)
            return True  # Pipeline chooses re-observation or the terminal route; no input here.
        except Exception as error:
            print(f"[异常恢复] {argv.node_name}：记录或执行恢复失败：{error}", flush=True)
            return False
