"""Read the five guild milestones on the current 720p Pipeline frame."""

import time
from dataclasses import dataclass, field

import numpy as np

from bootstrap import configure_runtime

configure_runtime()

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition

from common import param_mode
from maa_ops import box_center, click_point, find_match


TIERS = {50: 212, 120: 308, 350: 403, 500: 498, 650: 594}
ICON_Y = 1070
# Sample the rim and its halo, not the item artwork, amount or progress bar.
_Y, _X = np.ogrid[-41:42, -41:42]
_R2 = _X**2 + _Y**2
_ARC = (_X < 5) | (_Y < 12)
RIM = (_R2 >= 32**2) & (_R2 < 36**2) & _ARC
HALO = (_R2 >= 36**2) & (_R2 <= 41**2) & _ARC


@dataclass
class GuildScan:
    submitted: set[int] = field(default_factory=set)
    last_row: tuple | None = None
    frames: int = 0
    since: float = 0.0

    def settled(self, row, dim):
        now = time.monotonic()
        if self.last_row != row:
            self.last_row = row
            self.since = now
            self.frames = 0
        self.frames += 1
        # A dim phase is inconclusive. Give the next Pipeline frames a chance to light up.
        return self.frames >= 2 if not dim else self.frames >= 4 and now - self.since >= 1.2


_SCANS: dict[str, GuildScan] = {}


def _progress(image, x):
    blue, green, red = np.median(image[1119:1128, x - 4:x + 5], axis=(0, 1))
    if red >= 205 and 110 <= green <= 198 and blue <= 65:
        return True
    if 40 <= min(blue, green, red) and max(blue, green, red) <= 105 and abs(red - blue) < 32:
        return False
    return None


def _lit(image, x):
    patch = image[ICON_Y - 41:ICON_Y + 42, x - 41:x + 42]
    # Both the blue and the bronze idle rims are bright. Look for light beyond
    # the plain outline or a highlight over it, regardless of its angular position.
    light = patch.mean(axis=2)
    return np.count_nonzero(light[HALO] >= 115) >= 24 or np.count_nonzero(light[RIM] >= 215) >= 14


def _read_row(context, image):
    if image.shape != (1280, 720, 3) or not find_match(context, image, "__DailyGuildRewardRow", strict=True):
        return None
    reached, checked, lit = [], [], []
    for index, (tier, x) in enumerate(TIERS.items()):
        active = _progress(image, x)
        if active is None or (active and len(reached) != index):
            return None
        if not active:
            continue
        reached.append(tier)
        if find_match(context, image, "__DailyGuildRewardCheck", (x - 21, 1053, 43, 35), strict=True):
            checked.append(tier)
        elif _lit(image, x):
            lit.append(tier)
    return tuple(reached), tuple(checked), tuple(lit)


@AgentServer.custom_recognition("DailyGuildRewardState")
class DailyGuildRewardState(CustomRecognition):
    def analyze(self, context, argv):
        try:
            scan = _SCANS[context.tasker.controller.uuid]
            mode = param_mode(argv.custom_recognition_param)
            image = argv.image
            # On a quiet frame the following empty-state node owns the full scan.
            if mode == "claim" and image.shape == (1280, 720, 3) and not any(
                _progress(image, x) and _lit(image, x) for x in TIERS.values()
            ):
                return self._miss("no_lit_milestone")
            row = _read_row(context, image)
            if row is None:
                scan.last_row = None
                return self._miss("waiting_for_guild_row")
            reached, checked, lit = row
            detail = {"reached": reached, "checked": checked, "lit": lit}
            # Returning here after a claim requires the reward dialog to have closed.
            # A fading halo on the previous tier must not block a different tier or the exit.
            available = tuple(tier for tier in lit if tier not in scan.submitted)
            if available:
                scan.last_row = None
                if mode == "claim":
                    x = TIERS[available[-1]]
                    return CustomRecognition.AnalyzeResult(box=(x - 10, ICON_Y - 10, 20, 20), detail=detail)
                return self._miss("reward_still_lit", **detail)
            pending = set(reached).difference(checked, scan.submitted)
            if mode == "empty" and scan.settled((reached, checked), bool(pending)):
                if not reached:
                    reason = "尚未达到 50 档"
                elif not pending:
                    reason = "已达标奖励均已领取"
                else:
                    reason = "连续观察未见可领取亮圈"
                print(f"[领取协会奖励] {reason}，返回主页。达标：{reached}，已勾选：{checked}。", flush=True)
                return CustomRecognition.AnalyzeResult(box=(48, 983, 95, 27), detail=detail)
            return self._miss("observing_reward_rims", **detail)
        except Exception as error:
            return self._miss("guild_recognition_failed", error=str(error))

    @staticmethod
    def _miss(reason, **detail):
        return CustomRecognition.AnalyzeResult(box=None, detail={"reason": reason, **detail})


@AgentServer.custom_action("DailyGuildRewardInteract")
class DailyGuildRewardInteract(CustomAction):
    def run(self, context, argv):
        try:
            key = context.tasker.controller.uuid
            mode = param_mode(argv.custom_action_param)
            if mode == "initialize":
                _SCANS[key] = GuildScan()
                return True
            if mode != "claim":
                return False
            scan = _SCANS[key]
            point = box_center(argv.box)
            tier = next((t for t, x in TIERS.items() if point == (x, ICON_Y)), None)
            if tier is None or tier in scan.submitted:
                return False
            # The highlight can rotate away during the local freeze wait. Recheck
            # the static prerequisites and blockers, not the same animation phase.
            image = context.tasker.controller.post_screencap().wait().get()
            if image is None or not find_match(context, image, "__DailyGuildRewardReady", strict=True):
                return False
            row = _read_row(context, image)
            if row is None or tier not in row[0] or tier in row[1]:
                return False
            scan.submitted.add(tier)
            print(f"[领取协会奖励] 识别到 {tier} 档亮圈，点击该档并等待领取物品弹窗。", flush=True)
            return click_point(context, point)
        except Exception as error:
            print(f"[领取协会奖励] 操作失败：{error}", flush=True)
            return False
