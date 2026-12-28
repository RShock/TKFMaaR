"""Execute one player-authored turn sequence inside an already open battle."""

import json
import os
import re
import struct
import time
import zlib
from pathlib import Path

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.pipeline import JActionType, JOCR, JRecognitionType, JSwipe

from common import safe_json_loads
from maa_ops import click_point

ROOT = Path("config/battle-axes")
PREFIX = re.compile(r"^\s*(?:第\s*)?\d{1,2}\s*(?:t|回合)\s*[:：,，、.]?\s*", re.I)
TOKEN = re.compile(r"([1-9])\s*(大|防|攻|ult|def|atk|u|d|f|a)?\s*(?:@\s*([1-9]))?", re.I)
POSITIONS = [(115, 1062), (223, 1011), (353, 960), (468, 947), (590, 896), (360, 640), (122, 640)]


def instruction(line, fallback):
    actions = {}
    for slot, kind, target in TOKEN.findall(PREFIX.sub("", line, count=1)):
        if int(slot) > 5:
            continue
        kind = kind.lower()
        action = "大" if kind in ("大", "ult", "u", "d") else "防" if kind in ("防", "def", "f") else "攻"
        actions[int(slot) - 1] = (action, int(target) if target else None)
    for index, action in enumerate(fallback):
        actions.setdefault(index, (action, None))
    return actions


def read_turn(words):
    label = None
    for word in words:
        match = re.search(r"TURN\s*(\d+)", word.text, re.I)
        if match:
            value = int(match[1])
            return value if 1 <= value <= 99 else None
        if "TURN" in word.text.upper():
            label = word.box
    if label is None:
        return None
    x, y, width, height = label
    # TURN and its number can be split. Ignore a number spanning WAVE and TURN.
    candidates = []
    for word in words:
        left, top, _, h = word.box
        if abs(top + h / 2 - y - height / 2) > height * 0.6 or left < x + width - height:
            continue
        if re.fullmatch(r"\d{1,2}", word.text.strip()) and int(word.text):
            candidates.append((left, int(word.text)))
    return min(candidates)[1] if candidates else None


def report(message):
    print(f"[帮打] {message}", flush=True)


class Battle:
    def __init__(self, context, axis_id, preview=None):
        self.context = context
        self.preview = preview
        if preview is not None:
            if axis_id is not None or not isinstance(preview, dict) or set(preview) != {"turns", "options"}:
                raise ValueError("网上轴参数无效")
            self.path = None
        else:
            if not isinstance(axis_id, str) or not re.fullmatch(r"[a-f0-9]{32}", axis_id):
                raise ValueError("请从帮打页选择已保存的轴")
            self.path = ROOT / f"{axis_id}.json"
        settings = ROOT / "settings.json"
        self.settings = json.loads(settings.read_text(encoding="utf-8-sig")) if settings.exists() else {}
        self.positions = []
        for i, point in enumerate(POSITIONS):
            x, y = map(int, self.settings.get(f"pos{i}", "%d,%d" % point).split(","))
            if not 0 <= x < 720 or not 0 <= y < 1280:
                raise ValueError("坐标超出游戏画面")
            self.positions.append((x, y))
        self.dead = set()
        self.turn = 0
        self.target = None
        self.load_axis()

    def load_axis(self):
        data = self.preview if self.path is None else json.loads(self.path.read_text(encoding="utf-8-sig"))
        if not isinstance(data["turns"], str) or len(data["turns"]) > 20000:
            raise ValueError("回合指令格式无效或过长")
        self.lines = data["turns"].rstrip().split("\n")
        if not any(line.strip() for line in self.lines):
            raise ValueError("轴内容为空")
        self.options = data["options"]
        self.enemies = int(self.options["enemies"])
        self.first = int(self.options["first"])
        if not (1 <= self.first <= 99 and 1 <= int(self.options["target"]) <= self.enemies <= 5):
            raise ValueError("轴的起始回合或目标设置错误")
        if not re.fullmatch("[攻防大]{5}", self.options["fallback"]):
            raise ValueError("默认动作格式错误")

    def seconds(self, key, default, minimum=0):
        return min(600, max(minimum, float(self.settings.get(key, default))))

    def check(self):
        if self.context.tasker.stopping:
            raise InterruptedError("用户停止")

    def wait(self, seconds):
        end = time.monotonic() + seconds
        while True:
            self.check()
            remaining = end - time.monotonic()
            if remaining <= 0:
                return
            time.sleep(min(0.1, remaining))

    def ocr(self, frame, roi):
        self.check()
        result = self.context.run_recognition_direct(JRecognitionType.OCR, JOCR(roi=roi, threshold=0.60), frame)
        return result.filtered_results if result and result.hit else []

    def tap(self, point):
        self.check()
        if not click_point(self.context, point):
            raise RuntimeError("点击发送失败")

    def act(self, slot, kind, target):
        if target is not None:
            target = min(target, self.enemies)
            delta = target - self.target
            for step in range(abs(delta)):
                self.tap(self.positions[5 if delta > 0 else 6])
                self.wait(0.1)
                if step + 1 < abs(delta):
                    self.wait(self.seconds("switchGap", 0.2))
            if delta:
                self.target = target
                self.wait(self.seconds("switchSettle", 0.2))
        x, y = self.positions[slot]
        if kind in ("大", "防"):
            self.check()
            distance = max(1, min(1279, int(self.settings.get("distance", 154))))
            end_y = min(1279, max(0, y + (distance if kind == "防" else -distance)))
            result = self.context.run_action_direct(
                JActionType.Swipe,
                JSwipe(begin=(x, y), end=[(x, end_y)], duration=[round(self.seconds("drag", 0.5, 0.05) * 1000)]),
            )
            if not result or not result.success:
                raise RuntimeError("滑动发送失败")
            if kind == "大":
                self.wait(0.1)
        if kind != "防":
            self.tap((x, y))
            self.wait(0.2)
        self.wait(self.seconds("gap", 0.2))

    def snapshot(self, frame):
        if not self.settings.get("debug"):
            return
        try:
            folder = Path("debug/battle-assist")
            folder.mkdir(parents=True, exist_ok=True)
            def chunk(kind, payload):
                return struct.pack(">I", len(payload)) + kind + payload + struct.pack(">I", zlib.crc32(kind + payload))

            header = struct.pack(">2I5B", frame.shape[1], frame.shape[0], 8, 2, 0, 0, 0)
            rgb = b"".join(b"\0" + row[:, ::-1].tobytes() for row in frame)
            encoded = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(rgb, 1)) + chunk(b"IEND", b"")
            (folder / f"{time.time_ns()}-T{self.turn}.png").write_bytes(encoded)
        except OSError as error:
            report(f"保存截图失败：{error}")

    def play(self):
        index = max(0, self.turn - self.first)
        line = self.lines[index] if index < len(self.lines) else self.lines[-1] if self.options["repeat"] else ""
        actions = instruction(line, self.options["fallback"])
        report(f"第 {self.turn} 回合 · {line or '默认动作'}")
        for slot, (kind, target) in actions.items():
            if slot not in self.dead:
                self.act(slot, kind, target)

    def run(self):
        next_poll = next_death = 0
        lost = done = None
        ready = 0
        counter = self.settings.get("counter", False)
        settle = self.seconds("settle", 1)
        report("检查当前战斗画面")
        while True:
            self.check()
            capture = self.context.tasker.controller.post_screencap().wait()
            frame = capture.get() if capture.succeeded else None
            if frame is None or frame.shape[:2] != (1280, 720):
                raise RuntimeError("需要 720×1280 竖屏游戏画面")
            if any(re.search("胜利|勝利|失败|失敗|Victory|Defeat", word.text, re.I)
                   for word in self.ocr(frame, (0, 0, 720, 384))):
                if not self.turn:
                    raise RuntimeError("当前已在结算画面，请先手动进入战斗")
                return "战斗结算"
            now = time.monotonic()
            if now >= next_death:
                next_death = now + self.seconds("deathInterval", 1, 0.2)
                for word in self.ocr(frame, (0, 896, 720, 384)):
                    if re.search("DEAD|死亡", word.text, re.I):
                        center = word.box[0] + word.box[2] / 2
                        slot = min(range(5), key=lambda i: abs(self.positions[i][0] - center))
                        if slot not in self.dead:
                            report(f"角色 {slot + 1} 阵亡")
                            self.dead.add(slot)
                if len(self.dead) == 5 or (self.dead and self.settings.get("exitDeath")):
                    return "全员阵亡" if len(self.dead) == 5 else "阵亡退出"
            # Check the first frame and every frame about to issue a turn, including retries.
            due = self.turn > 0 and done is None and now >= ready
            turn = None
            if not self.turn or due or now >= next_poll:
                next_poll = now + self.seconds("interval", 1, 0.2)
                words = self.ocr(frame, (0, 93, 252, 48))
                observed = read_turn(words)
                on_screen = observed is not None
                if counter and not on_screen and any("TURN" in word.text.upper() for word in words):
                    on_screen = any("WAVE" in word.text.upper() for word in self.ocr(frame, (0, 45, 252, 48)))
                if not on_screen:
                    if not self.turn:
                        raise RuntimeError("未识别到战斗回合，请先进入战斗并关闭自动战斗，再点击帮打")
                    if lost is None:
                        lost = now
                    if now - lost >= self.seconds("lost", 10, 1):
                        return "战斗信息持续消失"
                    self.wait(self.seconds("poll", 0.2, 0.05))
                    continue
                lost = None
                if not counter:
                    if self.turn and observed > self.turn + 3:
                        raise RuntimeError("战斗回合跳变过大，请确认当前画面")
                    turn = observed
            if counter and (not self.turn or (done is not None and now - done >= settle)):
                turn = self.turn + 1 if self.turn else self.first
            if turn and turn != self.turn:
                self.load_axis()
                self.turn = turn
                if self.target is None or self.options["reset"]:
                    self.target = int(self.options["target"])
                self.target = max(1, min(self.target, self.enemies))
                ready, done = time.monotonic() + settle, None
            elif due:
                self.snapshot(frame)
                self.play()
                done = time.monotonic()
            elif done is not None and not counter and now - done >= self.seconds("retry", 30, 1):
                report(f"第 {self.turn} 回合超时，重新出手")
                ready, done = now + settle, None
            self.wait(self.seconds("poll", 0.2, 0.05))


@AgentServer.custom_action("TkfmBattleAssist")
class TkfmBattleAssist(CustomAction):
    def run(self, context, argv):
        if os.environ.get("TKFM_ENABLE_BATTLE_ASSIST") != "1":
            report("实验功能未启用，已停止。")
            return False
        raw = argv.custom_action_param
        param = safe_json_loads(raw, {}) if isinstance(raw, str) else raw
        try:
            if not isinstance(param, dict):
                raise ValueError("请从帮打页启动")
            result = Battle(context, param.get("id"), param.get("preview")).run()
        except Exception as error:
            report(f"停止 · {error}")
            return False
        report(result)
        return True
