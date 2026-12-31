import re
import unicodedata

from bootstrap import configure_runtime

configure_runtime()

import numpy as np
from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition
from maa.pipeline import JOCR

from common import param_dict
from maa_ops import find_match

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
        param = param_dict(argv.custom_recognition_param)
        if param is None:
            return CustomRecognition.AnalyzeResult(box=None, detail={"reason": "invalid_parameters"})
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


def _search_refill_available(context):
    # The detail page still owns every input, confirmation and consumption limit.
    if any(context.get_hit_count(name) for name in (
        "DailyStaminaWaitBattleResult", "DailyStaminaSweepResultDispatch", "DailyStaminaCurrencyPurchasedState"
    )):
        return False
    for entry, confirm in (
        ("DailyStaminaRefillWithPotionWhenLow", "DailyStaminaUsePotionPopup"),
        ("DailyStaminaRefillWithCurrencyWhenLow", "DailyStaminaBuyStaminaPopup"),
    ):
        if (context.get_node_data(entry) or {}).get("enabled") is not True:
            continue
        node = context.get_node_data(confirm) or {}
        if node.get("enabled") is True and context.get_hit_count(confirm) < int(node.get("max_hit", 0)):
            return True
    return False


def _red_cost_box(context, image):
    # Red and dark digits have the same strokes in the green channel. Use the original
    # Maa template, ROI, threshold and random ordering, then check colour on the source frame.
    neutral = np.repeat(image[:, :, 1:2], 3, axis=2)
    match = find_match(context, neutral, "CustomStageTargetImage")
    if match is None:
        return None
    x, y, w, h = map(int, match.box)
    patch = image[y : y + h, x : x + w, :3].astype(np.int16)
    red = patch[:, :, 2] - np.maximum(patch[:, :, 0], patch[:, :, 1])
    return match.box if np.count_nonzero(red >= 40) >= max(8, w * h // 20) else None


@AgentServer.custom_recognition("CustomStageCostState")
class CustomStageCostState(CustomRecognition):
    def analyze(self, context, argv):
        param = param_dict(argv.custom_recognition_param) or {}
        mode = param.get("mode")
        try:
            refill = _search_refill_available(context)
            if mode == "red_target":
                box = _red_cost_box(context, argv.image) if refill else None
                return CustomRecognition.AnalyzeResult(box=box, detail={"mode": mode, "refill": refill})
            if refill or mode not in {"home_low", "map_low"}:
                return CustomRecognition.AnalyzeResult(box=None, detail={"mode": mode, "refill": refill})

            low = context.get_node_data("DailyStaminaPresetStaminaLow") or {}
            rule = param_dict(low["recognition"]["param"]["custom_recognition_param"])
            required = int(rule["cost"]) + int(rule.get("reserve", 0))
            roi = tuple(param["roi"])
            result = context.run_recognition_direct(
                "OCR", JOCR(roi=roi, only_rec=True, threshold=0.6), argv.image
            )
            # A lone number may be the capacity or a timer. Never infer zero on an OCR miss.
            text = result.filtered_results[0].text if result and len(result.filtered_results) == 1 else ""
            counter = re.fullmatch(r"([0-9]{1,4})/([0-9]{1,4})", re.sub(r"\s+", "", unicodedata.normalize("NFKC", text)))
            stamina = int(counter[1]) if counter and int(counter[2]) > 0 else None
            box = roi if stamina is not None and stamina < required else None
            if mode == "map_low" and stamina is None:
                box = _red_cost_box(context, argv.image)
            return CustomRecognition.AnalyzeResult(
                box=box, detail={"mode": mode, "stamina": stamina, "required": required, "text": text}
            )
        except Exception as error:
            return CustomRecognition.AnalyzeResult(box=None, detail={"mode": mode, "error": str(error)})


@AgentServer.custom_recognition("DailyStaminaSweepTicketState")
class DailyStaminaSweepTicketState(CustomRecognition):
    def analyze(self, context, argv):
        param = param_dict(argv.custom_recognition_param) or {}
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


def _preview_stamina(context, image, y):
    # The left pill is stamina. Exclude its lightning icon and the ticket column.
    result = context.run_recognition_direct(
        "OCR", JOCR(roi=(249, y - 19, 99, 38), only_rec=True, threshold=0.6), image
    )
    if not result or len(result.filtered_results) != 1:
        return None
    text = re.sub(r"\s+", "", unicodedata.normalize("NFKC", result.filtered_results[0].text))
    if re.fullmatch(r"[0-9]{1,6}|[0-9]{1,3},[0-9]{3}", text):
        return int(text.replace(",", ""))
    return None


def _selected_sweeps(context, image, cost, before):
    label = find_match(context, image, "__CustomStageScoreSweepCount")
    count = None
    if label:
        if len(label.filtered_results) != 1:
            return None
        match = re.fullmatch(r"[扫掃][荡蕩]([1-9][0-9]*)次", re.sub(r"\s+", "", label.filtered_results[0].text))
        if not match:
            return None
        count = int(match[1])
    # The white quantity label can be faint. Use the preview difference when exact,
    # and reject conflicting readings rather than interpreting a miss as one run.
    if before is not None:
        after = _preview_stamina(context, image, 730)
        if after is not None:
            used = before - after
            if used <= 0 or used % cost or (count is not None and used != count * cost):
                return None
            return used // cost
    return count


@AgentServer.custom_recognition("CustomStageSweepBudget")
class CustomStageSweepBudget(CustomRecognition):
    def analyze(self, context, argv):
        param = param_dict(argv.custom_recognition_param)
        if not isinstance(param, dict):
            return self._miss("invalid_budget")
        cost, limit, mode = param.get("cost"), param.get("max_sweeps"), param.get("mode")
        if type(cost) is not int or not 1 <= cost <= 999 or type(limit) is not int or limit < 1:
            return self._miss("invalid_budget")
        image = argv.image
        if not find_match(context, image, "__DailyAffairsSettingsTitle"):
            return self._miss("not_sweep_settings")
        before = _preview_stamina(context, image, 648)
        if mode == "max":
            # MAX never needs more runs than the stamina currently available.
            if before is None or not 2 <= before // cost <= limit:
                return self._miss("keep_initial_selection", stamina=before, limit=limit)
            button = find_match(context, image, "__DailyAffairsMaxDiamond")
            count = before // cost
        elif mode == "submit":
            # A refill can resume directly at the start button. Check tickets here too.
            button = find_match(context, image, "__DailyAffairsSweepStart")
            if not button or not find_match(context, image, "DailyStaminaSweepTicketSufficient"):
                return self._miss("start_or_tickets_missing")
            count = _selected_sweeps(context, image, cost, before)
            if count is None or count > limit or (before is not None and count * cost > before):
                return self._miss("unconfirmed_or_excessive_count", count=count, stamina=before, limit=limit)
        else:
            return self._miss("invalid_mode")
        if not button:
            return self._miss("button_missing")
        return CustomRecognition.AnalyzeResult(
            box=tuple(button.box), detail={"count": count, "score_gain": count * cost * 10, "limit": limit}
        )

    @staticmethod
    def _miss(reason, **detail):
        return CustomRecognition.AnalyzeResult(box=None, detail={"reason": reason, **detail})
