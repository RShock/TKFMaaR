"""Recognize interruptions and bound login recovery independently of popups."""

import time

from bootstrap import configure_runtime

configure_runtime()

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition
import numpy as np

from common import param_mode, safe_json_loads
from interaction import ClickRecognitionCenter


COMMON_RECOVERY_ANCHOR = "TkfmCommonRecoveryState"
COMMON_RECOVERY_LIMIT = 4
NO_RECOVERY_TARGET = "unrecognized"

_LOGIN_DEADLINES: dict[str, float] = {}
_RESTORED_RECRUITMENT_PENDING: dict[str, dict] = {}
LOGIN_RECOVERY_LIMIT = 2
LOGIN_RECOVERY_SECONDS = 90
LOADING_WAIT_SECONDS = 60
LOADING_CLEAR_SECONDS = 0.5
LOADING_POLL_SECONDS = 0.25
LOADING_STRIP = (200, 1212, 320, 28)
LOADING_GLYPHS = (
    ("__CommonLoadingGlyphs", "loading"),
    ("__CommonConnectingGlyphs", "connecting"),
)


def loading_state(context, image):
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


@AgentServer.custom_action("TkfmWaitForLoading")
class TkfmWaitForLoading(CustomAction):
    def run(self, context, argv):
        try:
            deadline = time.monotonic() + LOADING_WAIT_SECONDS
            mode = param_mode(argv.custom_action_param)
            if mode in ("login", "login_resource_check"):
                login_deadline = _LOGIN_DEADLINES.get(context.tasker.controller.uuid)
                if login_deadline is None:
                    return False
                deadline = min(deadline, login_deadline)

            clear_since = None
            while not context.tasker.stopping and time.monotonic() < deadline:
                job = context.tasker.controller.post_screencap().wait()
                image = job.get() if job.succeeded else None
                now = time.monotonic()
                if now >= deadline:
                    break
                valid_capture = image is not None and image.size > 0
                is_loading = valid_capture and loading_state(context, image) is not None
                if valid_capture and not is_loading and mode in ("resource_check", "login_resource_check"):
                    resource_check = context.run_recognition("GameWaitResourceCheck", image)
                    is_loading = resource_check is not None and resource_check.hit
                if not valid_capture or is_loading:
                    clear_since = None
                elif clear_since is None:
                    clear_since = now
                elif now - clear_since >= LOADING_CLEAR_SECONDS:
                    return True
                delay = min(LOADING_POLL_SECONDS, deadline - time.monotonic())
                if delay > 0:
                    time.sleep(delay)

            if not context.tasker.stopping:
                print("[异常恢复] 加载等待已达上限，进入故障处理。", flush=True)
            return False
        except Exception as error:
            print(f"[异常恢复] 加载等待失败：{error}", flush=True)
            return False


def recovered_recruitment_pending(context, pending):
    evidence = _RESTORED_RECRUITMENT_PENDING.get(context.tasker.controller.uuid, {})
    return bool(evidence.get("complete") and evidence.get("pending") == pending)


def clear_recovered_recruitment_pending(context):
    _RESTORED_RECRUITMENT_PENDING.pop(context.tasker.controller.uuid, None)


@AgentServer.custom_recognition("TkfmRecoveryLoginState")
class TkfmRecoveryLoginState(CustomRecognition):
    def analyze(self, context, argv):
        mode = None
        try:
            mode = param_mode(argv.custom_recognition_param)
            used = context.get_hit_count("TkfmRecoveryLoginBegin")
            deadline = _LOGIN_DEADLINES.get(context.tasker.controller.uuid)
            if mode == "available":
                hit = used < LOGIN_RECOVERY_LIMIT
            elif mode == "expired":
                # Missing initialization must fail closed inside a login subtask.
                hit = deadline is None or time.monotonic() >= deadline
            elif mode == "active":
                hit = deadline is not None and time.monotonic() < deadline
            else:
                return CustomRecognition.AnalyzeResult(box=None, detail={"reason": "invalid_login_mode"})
            return CustomRecognition.AnalyzeResult(
                box=(0, 0, 720, 1280) if hit else None,
                detail={"mode": mode, "attempts": used, "limit": LOGIN_RECOVERY_LIMIT,
                        "remaining_seconds": max(0, deadline - time.monotonic()) if deadline else 0},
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
            key = context.tasker.controller.uuid
            if mode == "begin":
                # Recognition runs before the native hit increment. The action
                # sees the current attempt already counted, including the last one.
                attempt = context.get_hit_count("TkfmRecoveryLoginBegin")
                if not 1 <= attempt <= LOGIN_RECOVERY_LIMIT:
                    return False
                _LOGIN_DEADLINES[key] = time.monotonic() + LOGIN_RECOVERY_SECONDS
                _RESTORED_RECRUITMENT_PENDING[key] = {
                    "pending": context.get_anchor("TkfmRecruitmentPending"), "complete": False
                }
                print(f"[异常恢复] 接管登录，第{attempt}/{LOGIN_RECOVERY_LIMIT}次，"
                      f"本次最多{LOGIN_RECOVERY_SECONDS}秒；保留当前任务及资源账目。", flush=True)
                return True
            if mode in ("finish", "finish_member"):
                deadline = _LOGIN_DEADLINES.get(key)
                # The member action has its own wait for manual verification and
                # homepage confirmation. Only its successful route enters finish_member.
                if deadline is None or (mode == "finish" and time.monotonic() >= deadline):
                    return False
                _LOGIN_DEADLINES.pop(key, None)
                evidence = _RESTORED_RECRUITMENT_PENDING.get(key)
                if evidence is not None:
                    evidence["complete"] = True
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


@AgentServer.custom_recognition("TkfmRecoveryPopup")
class TkfmRecoveryPopup(CustomRecognition):
    def analyze(self, context, argv):
        try:
            param = argv.custom_recognition_param
            if isinstance(param, str):
                param = safe_json_loads(param, {})
            target = param.get("target") if isinstance(param, dict) else None
            if target not in (
                "TkfmRecoveryReturnTitleTarget",
                "GameCloseGift",
                "GameCloseAnnouncement",
                "GameCloseEventSignIn",
                "TkfmRecoveryMonthlyCardTarget",
                "TkfmRecoveryBackButtonTarget",
            ):
                return self._miss("invalid_popup_target")
            if target == "TkfmRecoveryMonthlyCardTarget" and (
                context.get_hit_count("TkfmRecoverySignIn") + context.get_hit_count("GameCloseSignIn") >= 1
            ):
                return self._miss("monthly_card_already_clicked_once")

            result = context.run_recognition(target, argv.image)
            if result is None or not result.hit:
                return self._miss("popup_not_found" if result is not None else "capture_or_recognition_failed")
            # A dimmed STEP page can still match the generic back arrow under the modal.
            if target == "TkfmRecoveryBackButtonTarget":
                gift = context.run_recognition("__GameGiftPage", argv.image)
                if gift and gift.hit:
                    for name in ("TkfmRecoverySessionExpiredTitle", "TkfmRecoverySessionExpiredButton"):
                        marker = context.run_recognition(name, argv.image)
                        if marker is None or marker.hit:
                            return self._miss("gift_prompt_covers_back")
            return CustomRecognition.AnalyzeResult(box=result.box, detail={"popup": target})
        except Exception as error:
            return CustomRecognition.AnalyzeResult(
                box=None, detail={"reason": "popup_recognition_error", "error": str(error)}
            )

    @staticmethod
    def _miss(reason):
        return CustomRecognition.AnalyzeResult(box=None, detail={"reason": reason})


@AgentServer.custom_action("TkfmRecoveryCommonAction")
class TkfmRecoveryCommonAction(CustomAction):
    def run(self, context, argv):
        try:
            mode = param_mode(argv.custom_action_param)
            if mode == "reset":
                return context.set_anchor(COMMON_RECOVERY_ANCHOR, "0:")

            param = argv.custom_action_param
            if isinstance(param, str):
                param = safe_json_loads(param, {})
            target = NO_RECOVERY_TARGET if mode in ("system_back", "unhandled") else param.get("target")
            if not isinstance(target, str) or not target:
                return False

            saved = context.get_anchor(COMMON_RECOVERY_ANCHOR) or "0:"
            used_text, previous = saved.split(":", 1)
            used = int(used_text)
            # Record only a selected recovery action or an explicit unmatched fallback.
            # Candidate probes on the same screenshot never mutate the count.
            stalled = target == NO_RECOVERY_TARGET or target == previous
            if stalled and used >= COMMON_RECOVERY_LIMIT:
                print(f"[异常恢复] {target}：无进展次数已达 {used}/{COMMON_RECOVERY_LIMIT}。", flush=True)
                return False
            if stalled:
                used += 1
                print(f"[异常恢复] {target}：无进展次数 {used}/{COMMON_RECOVERY_LIMIT}。", flush=True)
            if not context.set_anchor(COMMON_RECOVERY_ANCHOR, f"{used}:{target}"):
                return False

            if mode == "unhandled":
                return True
            if mode == "system_back":
                job = context.tasker.controller.post_click_key(4).wait()
                return job.succeeded
            if mode == "click":
                return ClickRecognitionCenter().run(context, argv)
            return False
        except Exception as error:
            print(f"[异常恢复] {argv.node_name}：记录或执行恢复失败：{error}", flush=True)
            return False
