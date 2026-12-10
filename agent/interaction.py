"""Execute recognition-based clicks at a deterministic center point."""

from bootstrap import configure_runtime

configure_runtime()

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction

from common import safe_json_loads
from maa_ops import box_center, click_point, find_match


@AgentServer.custom_action("DailyShopClickCenter")
@AgentServer.custom_action("ClickRecognitionCenter")
class ClickRecognitionCenter(CustomAction):
    def run(self, context, argv):
        try:
            param = argv.custom_action_param
            if isinstance(param, str):
                param = safe_json_loads(param, {})
            if param is None:
                param = {}
            if not isinstance(param, dict):
                return False
            hold_ms = param.get("hold_ms", 0)
            if type(hold_ms) is not int or not 0 <= hold_ms <= 300:
                return False
            box = argv.box
            if "recheck_roi" in param:
                box = self._recheck_box(context, argv, param["recheck_roi"])
                if box is None:
                    return False
            point = box_center(box)
            if point is None:
                return False
            succeeded = click_point(context, point, hold_ms=hold_ms)
            if param.get("log_input") is True:
                result = "成功" if succeeded else "失败"
                print(
                    f"[触控] {argv.node_name} 识别框 {tuple(box)}，中心 {point}，"
                    f"按压 {hold_ms} 毫秒，输入返回{result}。",
                    flush=True,
                )
            return succeeded
        except Exception as error:
            print(f"[ClickRecognitionCenter] {argv.node_name}: {error}", flush=True)
            return False

    @staticmethod
    def _recheck_box(context, argv, roi):
        if not isinstance(roi, list) or len(roi) != 4 or any(type(value) is not int for value in roi):
            return None
        rx, ry, rw, rh = roi
        if rx < 0 or ry < 0 or rw <= 0 or rh <= 0:
            return None

        # Re-run the node's page guards after the stability wait and use only their fresh box.
        image = context.tasker.controller.post_screencap().wait().get()
        match = find_match(context, image, argv.node_name) if image is not None and image.size else None
        if match is not None:
            x, y, width, height = map(int, match.box)
            if rx <= x < x + width <= rx + rw and ry <= y < y + height <= ry + rh:
                return x, y, width, height
        actual_box = None if match is None else tuple(match.box)
        print(f"[触控] {argv.node_name} 复核未通过，识别框 {actual_box}，允许区域 {roi}。", flush=True)
        return None


@AgentServer.custom_action("CustomStageEnterExpedition")
class CustomStageEnterExpedition(CustomAction):
    def run(self, context, argv):
        try:
            # Only an observed home-entry action can renew per-visit tab navigation.
            # Route/home-entry limits still bound the whole task; resource quotas stay intact.
            if not ClickRecognitionCenter().run(context, argv):
                return False
            node = "CustomStageOpenLimitedActivities"
            if context.get_hit_count(node) > 0 and not context.clear_hit_count(node):
                return False
            print("[自定义关卡] 已点击主页出征中点；本次进入重新允许尝试打开限时活动最多三次，体力、购买和列表滚动额度不变。", flush=True)
            return True
        except Exception as error:
            print(f"[自定义关卡] 进入出征失败：{error}", flush=True)
            return False
