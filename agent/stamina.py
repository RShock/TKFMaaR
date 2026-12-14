import re
import unicodedata

from bootstrap import configure_runtime

configure_runtime()

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition
from maa.pipeline import JOCR

from common import safe_json_loads

DEFAULT_SWEEP_TICKET_ROI = (430, 605, 110, 70)
DEFAULT_SWEEP_TICKET_MINIMUM = 20
_TICKET_SEPARATOR_PATTERN = r"[\s,，、。.·•'’`]*"
_TICKET_NUMBER_PATTERN = re.compile(rf"\d(?:{_TICKET_SEPARATOR_PATTERN}\d)*")
_OCR_DIGIT_TRANSLATION = str.maketrans(
    {
        "O": "0",
        "o": "0",
        "D": "0",
        "I": "1",
        "l": "1",
        "|": "1",
        "Z": "2",
        "S": "5",
        "B": "8",
    }
)


@AgentServer.custom_action("DailyStaminaCheckSelectedCase")
class DailyStaminaCheckSelectedCase(CustomAction):
    def run(self, context, argv):
        selection = (context.get_node_data("DailyStaminaExpectedCase") or {}).get("attach") or {}
        expected = selection.get("case_name")
        applied = (context.get_node_data("DailyStaminaAppliedCase") or {}).get("attach", {}).get("case_name")
        custom = applied == "__TKFM_CUSTOM_STAGE__"
        profile = selection.get("profile_id")
        merged = (context.get_node_data("CustomStageConfig") or {}).get("attach") or {}
        if (
            not expected
            or expected == "__TKFM_STAMINA_RESELECT__"
            or expected != applied
            or (custom and (not profile or profile != merged.get("profile_id")))
        ):
            saved_label = expected if expected and expected != "__TKFM_STAMINA_RESELECT__" else "未确认"
            print(
                f"[消耗体力] 关卡选择无法确认（已保存：{saved_label}，实际加载：{applied or '无'}）。"
                "请重新选择体力消耗关卡后再运行。",
                flush=True,
            )
            return False
        label = "自定义关卡" if applied == "__TKFM_CUSTOM_STAGE__" else applied
        print(f"[消耗体力] 本轮关卡策略「{label}」。", flush=True)
        return True


def _parse_sweep_ticket_count(text):
    normalized = unicodedata.normalize("NFKC", text)
    normalized = normalized.translate(_OCR_DIGIT_TRANSLATION)
    values = []
    for match in _TICKET_NUMBER_PATTERN.finditer(normalized):
        digits = re.sub(r"\D", "", match.group(0))
        if not digits or len(digits) > 7:
            continue
        values.append(int(digits))
    unique = set(values)
    return values[0] if len(unique) == 1 else None


def _sweep_ticket_roi(value):
    try:
        roi = tuple(int(item) for item in value)
    except (TypeError, ValueError):
        return DEFAULT_SWEEP_TICKET_ROI
    if len(roi) != 4 or roi[2] <= 0 or roi[3] <= 0:
        return DEFAULT_SWEEP_TICKET_ROI
    return roi


def _sweep_ticket_minimum(value):
    try:
        minimum = int(value)
    except (TypeError, ValueError):
        return DEFAULT_SWEEP_TICKET_MINIMUM
    return minimum if minimum >= 0 else DEFAULT_SWEEP_TICKET_MINIMUM


def _parse_stamina_text(text):
    normalized = text.replace(" ", "").replace("\\", "/").replace("|", "/")
    match = re.search(r"(\d{1,4})/(\d{1,4})", normalized)
    if match:
        return int(match.group(1))

    numbers = re.findall(r"\d+", normalized)
    if not numbers:
        return None
    if len(numbers) == 1:
        compact = numbers[0]
        for capacity in ("150", "50"):
            if len(compact) > len(capacity) and compact.endswith(capacity):
                return int(compact[: -len(capacity)])
        return int(compact)
    return int(numbers[0])


@AgentServer.custom_recognition("DailyStaminaCompare")
class DailyStaminaCompare(CustomRecognition):
    def analyze(self, context, argv):
        param = safe_json_loads(argv.custom_recognition_param, {})
        mode = param.get("mode", "enough")
        cost = int(param.get("cost", 0))
        reserve = int(param.get("reserve", 0))
        roi = tuple(param.get("stamina_roi", [500, 0, 180, 45]))

        detail = context.run_recognition_direct(
            "OCR",
            JOCR(
                expected=[],
                roi=roi,
                threshold=0.3,
                only_rec=True,
            ),
            argv.image,
        )
        texts = []
        if detail:
            for result in detail.all_results:
                text = getattr(result, "text", "")
                if text:
                    texts.append(text)

        stamina = _parse_stamina_text(" ".join(texts))
        if stamina is None:
            return CustomRecognition.AnalyzeResult(
                box=None,
                detail={
                    "reason": "stamina_parse_failed",
                    "texts": texts,
                    "mode": mode,
                    "cost": cost,
                    "reserve": reserve,
                },
            )

        enough = stamina >= cost + reserve
        hit = enough if mode == "enough" else not enough
        return CustomRecognition.AnalyzeResult(
            box=(roi[0], roi[1], roi[2], roi[3]) if hit else None,
            detail={
                "stamina": stamina,
                "cost": cost,
                "reserve": reserve,
                "mode": mode,
                "hit": hit,
                "texts": texts,
            },
        )


@AgentServer.custom_recognition("DailyStaminaSweepTicketState")
class DailyStaminaSweepTicketState(CustomRecognition):
    def analyze(self, context, argv):
        param = safe_json_loads(argv.custom_recognition_param, {})
        if not isinstance(param, dict):
            param = {}
        mode = param.get("mode", "fallback")
        minimum = _sweep_ticket_minimum(param.get("min_tickets", DEFAULT_SWEEP_TICKET_MINIMUM))
        roi = _sweep_ticket_roi(param.get("roi", DEFAULT_SWEEP_TICKET_ROI))

        texts = []
        ocr_error = None
        try:
            detail = context.run_recognition_direct(
                "OCR",
                JOCR(
                    expected=[],
                    roi=roi,
                    threshold=0.3,
                    only_rec=True,
                ),
                argv.image,
            )
            if detail:
                for result in detail.all_results:
                    text = getattr(result, "text", "")
                    if text and text.strip():
                        texts.append(text.strip())
        except Exception as error:
            ocr_error = str(error)

        tickets = _parse_sweep_ticket_count("".join(texts))
        fallback = tickets is None or tickets < minimum
        if mode == "fallback":
            hit = fallback
        elif mode == "sufficient":
            hit = tickets is not None and not fallback
        else:
            hit = False

        if hit and fallback:
            if tickets is None:
                print(
                    "[消耗体力] 无法可靠识别第一排扫荡券数量，"
                    f"按低于{minimum}处理；跳过自动扫荡，关闭设置页并改为出征。OCR={texts}",
                    flush=True,
                )
            else:
                print(
                    f"[消耗体力] 第一排扫荡券 {tickets:,}，低于{minimum}；"
                    "跳过自动扫荡，关闭设置页并改为出征。",
                    flush=True,
                )

        return CustomRecognition.AnalyzeResult(
            box=roi if hit else None,
            detail={
                "mode": mode,
                "hit": hit,
                "tickets": tickets,
                "minimum": minimum,
                "fallback": fallback,
                "texts": texts,
                "ocr_error": ocr_error,
                "roi": roi,
            },
        )
