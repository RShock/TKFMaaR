import time

from bootstrap import configure_runtime

configure_runtime()

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition

from common import ControllerSessions, param_dict
from maa_ops import recognize
from shop_session import MAX_DOWN_SCROLLS, MAX_PURCHASE_ATTEMPTS, SHOP_NAMES, Purchase, ShopScan, ShopSession


SHOP_COLUMNS = [
    ("left", 70, 182, 84),
    ("middle", 255, 180, 265),
    ("right", 435, 180, 446),
]

_SESSIONS = ControllerSessions[ShopSession]()


def _miss(reason, **detail):
    return CustomRecognition.AnalyzeResult(box=None, detail={"reason": reason, **detail})


def _card_click_box(slot):
    x, y, width, height = slot["click_box"]
    return (x + width // 2 - 8, y + height // 2 - 8, 16, 16)


def _selected_targets(context, node_names):
    """Read enabled image targets; no OCR fallback is allowed for shop items."""
    if not isinstance(node_names, list):
        return []
    targets = []
    for node_name in node_names:
        if not isinstance(node_name, str):
            continue
        node = context.get_node_data(node_name)
        if not isinstance(node, dict) or node.get("enabled") is not True:
            continue
        config = node.get("attach", {})
        recognition = node.get("recognition", {})
        if not isinstance(config, dict) or not isinstance(recognition, dict):
            continue
        if config.get("available") is False:
            continue
        name = config.get("target_name")
        if not isinstance(name, str) or not name or recognition.get("type") != "TemplateMatch":
            continue
        policy = context.get_node_data(config.get("policy_node", "")) or {}
        # Missing or malformed policy must not silently enable full-price purchases.
        policy_attach = policy.get("attach", {}) if isinstance(policy, dict) else {}
        discount_only = not isinstance(policy_attach, dict) or policy_attach.get("discount_only") is not False
        discount_node = config.get("discount_node")
        if discount_only and not discount_node:
            continue
        targets.append(
            {
                "node": node_name,
                "raw": name,
                "discount_node": discount_node if discount_only else None,
                "discount_only": discount_only,
                "group": config.get("policy_node"),
            }
        )
    return targets


def _recognition_score(result):
    scores = [
        score
        for entry in (getattr(result, "all_results", None) or [])
        if isinstance(score := getattr(entry, "score", None), (int, float))
    ]
    return max(scores, default=None)


def _box_tuple(box):
    if isinstance(box, (list, tuple)) and len(box) == 4:
        try:
            return tuple(int(value) for value in box)
        except (TypeError, ValueError):
            return None
    return None


def _purchase_button_match(context, image):
    pending = _SESSIONS.require(context).pending
    if pending is None:
        return _miss("no_pending_item")
    reason = pending.blocked_reason(time.monotonic())
    if reason:
        return _miss(reason, attempts=pending.attempts)

    result = context.run_recognition("__DailyShopPurchaseButton", image)
    if result is None or not result.hit:
        return CustomRecognition.AnalyzeResult(
            box=None,
            detail={"reason": "purchase_button_not_found", "recognition_started": result is not None},
        )

    matches = list(getattr(result, "filtered_results", []) or [])
    if matches:
        best = max(
            matches,
            key=lambda entry: getattr(entry, "score", 0)
            if isinstance(getattr(entry, "score", 0), (int, float))
            else 0,
        )
        box = _box_tuple(getattr(best, "box", None))
        score = getattr(best, "score", None)
    else:
        box = _box_tuple(getattr(result, "box", None))
        score = _recognition_score(result)
    if box is None or box[2] < 16 or box[3] < 12:
        return CustomRecognition.AnalyzeResult(
            box=None, detail={"reason": "purchase_button_box_invalid"}
        )
    x, y, width, height = box
    click_box = (x + width // 2 - 8, y + height // 2 - 6, 16, 12)
    return CustomRecognition.AnalyzeResult(
        box=click_box,
        detail={
            "reason": "purchase_button_matched",
            "score": score,
            "template_box": box,
            "click_box": click_box,
            "click_point": (x + width // 2, y + height // 2),
            "target": pending.target,
            "selection_method": "TemplateMatch",
            "attempt": pending.attempts + 1,
            "attempt_limit": MAX_PURCHASE_ATTEMPTS,
        },
    )


def _visible_slots(context, image, shop_id):
    if shop_id not in ("exchange", "guild"):
        return []
    node_name = "__DailyShopExchangeCurrency" if shop_id == "exchange" else "__DailyShopGuildCurrency"
    result = context.run_recognition(node_name, image)
    anchors = sorted(getattr(result, "filtered_results", []) or [], key=lambda item: (item.box[1], item.box[0]))
    slots = {}
    row_y = None
    row_index = -1
    for anchor in anchors:
        y = anchor.box[1] - (332 if shop_id == "exchange" else 330)
        if y < 260 or y + 365 > 1045:
            continue
        if row_y is None or abs(y - row_y) > 10:
            row_y = y
            row_index += 1
        for column, x, width, anchor_x in SHOP_COLUMNS:
            if abs(anchor.box[0] - anchor_x) <= 5:
                roi = (x, y, width, 365)
                name = f"row_{row_index}_{column}"
                if name not in slots or anchor.score > slots[name]["anchor_score"]:
                    slots[name] = {
                        "name": name,
                        "card_roi": roi,
                        "click_box": roi,
                        "anchor_score": anchor.score,
                    }
                break
    return list(slots.values())


def _check_target(context, image, roi, target):
    result = recognize(context, image, target["node"], roi)
    matched = result is not None and result.hit
    check = {
        "target": target["raw"], "group": target["group"], "discount_only": target["discount_only"],
        "mode": "TemplateMatch", "score": _recognition_score(result), "template_hit": matched,
        "recognition_started": result is not None,
    }
    if matched and target["discount_node"]:
        x, y, width, _ = roi
        discount = recognize(context, image, target["discount_node"], (x, y, width, 100))
        matched = discount is not None and discount.hit
        check.update(discount_score=_recognition_score(discount), discount_hit=matched)
    check["matched"] = matched
    return check


def _inspect_card(context, image, targets, slot, shop_id, scan: ShopScan):
    name, roi = slot["name"], slot["card_roi"]
    detail = {"slot": name, "roi": roi, "checks": []}
    sold_out = recognize(context, image, "__DailyShopSoldOut", roi)
    if sold_out is None or sold_out.hit:
        detail.update(reason="sold_out" if sold_out is not None else "sold_out_check_failed",
                      sold_out_score=_recognition_score(sold_out))
        key = (scan.position, name)
        if sold_out is not None and key not in scan.reported_sold_out:
            print(f"[商城购买] {SHOP_NAMES[shop_id]}商品卡片检测到SOLD OUT，已售罄，跳过。", flush=True)
            scan.reported_sold_out.add(key)
        return [], detail

    detail["anchor_score"] = slot["anchor_score"]
    matched = []
    for target in targets:
        check = _check_target(context, image, roi, target)
        detail["checks"].append(check)
        if check["matched"]:
            matched.append(target["node"])
    return matched, detail


def _read_visible_items(context, image, targets, shop_id, scan):
    visible, diagnostics = [], []
    slots = _visible_slots(context, image, shop_id)
    if not slots:
        diagnostics.append({"reason": "card_anchors_unconfirmed", "shop_id": shop_id})
    for slot in slots:
        matched, detail = _inspect_card(context, image, targets, slot, shop_id, scan)
        diagnostics.append(detail)
        if matched:
            visible.append({"slot": slot["name"], "matched_nodes": matched, "box": _card_click_box(slot)})
    return visible, diagnostics


def _select_candidate(shop_id, scan, targets, visible):
    # Configuration priority wins over physical card order. No click or debit here.
    skipped = []
    for target in targets:
        for item in visible:
            node, slot = target["node"], item["slot"]
            if node not in item["matched_nodes"]:
                continue
            if scan.visited(node, slot):
                skipped.append({"target": target["raw"], "slot": slot, "reason": "already_handled"})
                continue
            return Purchase(shop_id, node, target["raw"], scan.position, slot), item["box"], skipped
    return None, None, skipped


def _pending_detail_matches(context, _image):
    pending = _SESSIONS.require(context).pending
    if pending is None:
        return _miss("no_pending_item")
    node = context.get_node_data(pending.node)
    if not isinstance(node, dict) or node.get("enabled") is not True:
        return _miss("target_not_selected")
    return CustomRecognition.AnalyzeResult(
        box=(0, 0, 1, 1),
        detail={
            "shop_id": pending.shop_id, "slot": pending.slot, "position": pending.position,
            "target": pending.target, "selection_method": "TemplateMatch", "matched": True,
            "detail_policy": "image_match_buy_directly",
        },
    )


def _analyze_target_item(context, argv, default_shop_id):
    session = _SESSIONS.require(context)
    session.pending = None
    param = param_dict(argv.custom_recognition_param)
    if param is None or param.get("shop_id", default_shop_id) != default_shop_id:
        return _miss("invalid_parameters")
    shop_id = default_shop_id
    scan = session.scans[shop_id]
    targets = _selected_targets(context, param.get("target_nodes", []))
    scan.has_targets = bool(targets)
    if not targets:
        return _miss("no_targets_selected", shop_id=shop_id)

    visible, diagnostics = _read_visible_items(context, argv.image, targets, shop_id, scan)
    pending, box, skipped = _select_candidate(shop_id, scan, targets, visible)
    detail = {
        "shop_id": shop_id, **scan.progress(), "targets": [target["raw"] for target in targets],
        "items": [{"slot": item["slot"], "matched_nodes": item["matched_nodes"]} for item in visible],
        "diagnostics": diagnostics, "skipped": skipped,
    }
    if pending is None:
        return _miss("no_target_visible", **detail)
    session.pending = pending
    detail.update(target=pending.target, slot=pending.slot, selection_method="TemplateMatch",
                  detail_policy="image_match_buy_directly")
    return CustomRecognition.AnalyzeResult(box=box, detail=detail)


@AgentServer.custom_action("DailyShopResetExchangeSession")
class DailyShopResetExchangeSession(CustomAction):
    def run(self, context, argv):
        _SESSIONS.start(context, ShopSession())
        return True


@AgentServer.custom_action("DailyShopMarkScrolled")
class DailyShopMarkScrolled(CustomAction):
    def run(self, context, argv):
        shop_id = (param_dict(argv.custom_action_param) or {}).get("shop_id")
        if shop_id not in ("exchange", "guild"):
            return False
        scan = _SESSIONS.require(context).scans[shop_id]
        if not scan.record_scroll():
            return False
        print(f"[商城] {SHOP_NAMES[shop_id]}：本轮第{scan.position}/{MAX_DOWN_SCROLLS}次下滚，继续扫描当前屏商品。", flush=True)
        return True


@AgentServer.custom_recognition("DailyShopCanScroll")
class DailyShopCanScroll(CustomRecognition):
    def analyze(self, context, argv):
        shop_id = (param_dict(argv.custom_recognition_param) or {}).get("shop_id")
        if shop_id not in ("exchange", "guild"):
            return _miss("invalid_parameters")
        session = _SESSIONS.get(context)
        if session is None:
            return _miss("session_not_initialized")
        scan = session.scans[shop_id]
        detail = {"shop_id": shop_id, **scan.progress()}
        if not scan.can_scroll:
            return _miss("scroll_limit_reached" if scan.has_targets else "no_targets_selected", **detail)
        return CustomRecognition.AnalyzeResult(box=(0, 0, 1, 1), detail={"reason": "scroll_to_find_target", **detail})


@AgentServer.custom_recognition("DailyShopVerifyPurchaseDetail")
class DailyShopVerifyPurchaseDetail(CustomRecognition):
    def analyze(self, context, argv):
        try:
            return _pending_detail_matches(context, argv.image)
        except Exception as error:
            return CustomRecognition.AnalyzeResult(
                box=None, detail={"reason": "recognition_error", "error": str(error)}
            )


@AgentServer.custom_recognition("DailyShopPurchaseReturnedToList")
class DailyShopPurchaseReturnedToList(CustomRecognition):
    def analyze(self, context, argv):
        try:
            param = param_dict(argv.custom_recognition_param) or {}
            shop_id = param.get("shop_id")
            pending = _SESSIONS.require(context).pending
            if shop_id not in ("exchange", "guild") or not pending or pending.shop_id != shop_id:
                return CustomRecognition.AnalyzeResult(box=None, detail={"reason": "no_matching_pending_item"})
            if not pending.can_check_list(time.monotonic()):
                return CustomRecognition.AnalyzeResult(box=None, detail={"reason": "waiting_for_purchase_result"})
            ready = context.run_recognition("__DailyShopPurchaseListReady", argv.image)
            if ready is None or not ready.hit:
                return CustomRecognition.AnalyzeResult(
                    box=None, detail={"reason": "list_not_confirmed_or_popup_visible"}
                )
            # Same-shop currency anchors must locate complete cards. The bottom
            # shop tab alone also appears behind a purchase modal.
            slots = _visible_slots(context, argv.image, shop_id)
            return CustomRecognition.AnalyzeResult(
                box=(0, 0, 1, 1) if slots else None,
                detail={
                    "reason": "purchase_returned_to_list" if slots else "card_anchors_unconfirmed",
                    "shop_id": shop_id,
                    "target": pending.target,
                    "purchase_confirmed": False,
                },
            )
        except Exception as error:
            return CustomRecognition.AnalyzeResult(
                box=None, detail={"reason": "list_check_failed", "error": str(error)}
            )


@AgentServer.custom_recognition("DailyShopPurchaseButtonReady")
class DailyShopPurchaseButtonReady(CustomRecognition):
    def analyze(self, context, argv):
        try:
            return _purchase_button_match(context, argv.image)
        except Exception as error:
            return CustomRecognition.AnalyzeResult(
                box=None, detail={"reason": "recognition_error", "error": str(error)}
            )


@AgentServer.custom_action("DailyShopRecordPurchaseAttempt")
class DailyShopRecordPurchaseAttempt(CustomAction):
    def run(self, context, argv):
        # Only the Pipeline's successful click edge reaches this action.
        pending = _SESSIONS.require(context).pending
        return pending is not None and pending.record_click(time.monotonic())


@AgentServer.custom_action("DailyShopRecordTargetOpened")
class DailyShopRecordTargetOpened(CustomAction):
    def run(self, context, argv):
        return _SESSIONS.require(context).mark_opened()


@AgentServer.custom_action("DailyShopMarkTargetPurchased")
class DailyShopMarkTargetPurchased(CustomAction):
    def run(self, context, argv):
        _SESSIONS.require(context).finish(confirmed=True)
        return True


@AgentServer.custom_action("DailyShopSkipPendingTarget")
class DailyShopSkipPendingTarget(CustomAction):
    def run(self, context, argv):
        session = _SESSIONS.require(context)
        item = session.pending
        if item and (param_dict(argv.custom_action_param) or {}).get("reason") == "returned_to_list":
            print(f"[商城购买] {item.target}付款页面已关闭，已回到{SHOP_NAMES[item.shop_id]}列表，继续检查剩余商品。", flush=True)
        session.finish(confirmed=False)
        return True


@AgentServer.custom_recognition("DailyShopExchangeTargetItem")
class DailyShopExchangeTargetItem(CustomRecognition):
    def analyze(self, context, argv):
        try:
            return _analyze_target_item(context, argv, "exchange")
        except Exception as error:
            return CustomRecognition.AnalyzeResult(
                box=None, detail={"reason": "recognition_error", "error": str(error)}
            )


@AgentServer.custom_recognition("DailyShopGuildTargetItem")
class DailyShopGuildTargetItem(CustomRecognition):
    def analyze(self, context, argv):
        try:
            return _analyze_target_item(context, argv, "guild")
        except Exception as error:
            return CustomRecognition.AnalyzeResult(
                box=None, detail={"reason": "recognition_error", "error": str(error)}
            )
