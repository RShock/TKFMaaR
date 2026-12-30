"""Scan the horizontal owned-card strip and export one ordered roster."""

import json
import re
import time
from dataclasses import dataclass
from datetime import datetime
from pathlib import Path
from tempfile import NamedTemporaryFile
from uuid import UUID, uuid4

import numpy as np
from maa.agent.agent_server import AgentServer
from maa.context import Context
from maa.custom_action import CustomAction
from maa.custom_recognition import CustomRecognition
from maa.pipeline import JActionType, JOCR, JRecognitionType, JSwipe, JTemplateMatch

from common import param_mode, safe_json_loads
from maa_ops import click_point, find_match
from tenkaassist_roster import CATALOG, SSR, import_code, make_url, match_character, name_key


STRIP_LEFT, STRIP_RIGHT = 64, 656
ICON_FROM_LEFT, CARD_WIDTH, CARD_PITCH = 54, 105, 112
NAME_ROI = (47, 975, 525, 67)
ASSETS = "CharacterRoster"
MAX_SWIPES = 240
INITIAL_CARD_READS = 3
MAX_CARD_READS = 6


class ScanError(RuntimeError):
    pass


@dataclass
class Card:
    icon_x: int
    portrait: tuple[np.ndarray, ...]

    @property
    def left(self) -> int:
        return self.icon_x - ICON_FROM_LEFT

    @property
    def fully_visible(self) -> bool:
        return self.left >= STRIP_LEFT - 2 and self.left + CARD_WIDTH <= STRIP_RIGHT + 2


@dataclass
class Page:
    image: np.ndarray
    cards: list[Card]


def roster_visible(context: Context, image: np.ndarray) -> bool:
    if image.shape[:2] != (1280, 720):
        return False
    # Normalized template matching alone can also see the button through a modal's dimmer.
    return bool(np.median(image[943:961, 643:676]) > 160 and find_match(context, image, "__CharacterRosterInfo"))


@AgentServer.custom_recognition("CharacterRosterPage")
class CharacterRosterPage(CustomRecognition):
    def analyze(self, context, argv):
        if roster_visible(context, argv.image):
            return (580, 927, 140, 53)
        return None


FILTER_STATES = {
    "Favorite": (546, 158, 45, 46),
    "SSR": (102, 876, 89, 48),
    "SR": (249, 876, 67, 48),
    "R": (394, 876, 44, 48),
    "N": (524, 876, 51, 48),
    "Catalog": (118, 468, 132, 40),
    "UltimateSort": (455, 245, 134, 41),
}


def filter_asset(context: Context, image: np.ndarray, name: str, roi):
    result = context.run_recognition_direct(
        JRecognitionType.TemplateMatch,
        JTemplateMatch(template=[f"{ASSETS}/{name}720.png"], roi=roi, method=10001, threshold=[0.91]),
        image,
    )
    return result.best_result if result is not None and result.hit else None


def filter_snapshot(context: Context, image: np.ndarray):
    if not find_match(context, image, "__CharacterRosterFilterTitle"):
        return None
    for name, roi in (
        ("UnrestrictedRoles", (108, 583, 477, 73)),
        ("UnrestrictedElements", (108, 718, 477, 76)),
        ("UnrestrictedStars", (113, 1006, 480, 34)),
    ):
        if filter_asset(context, image, name, roi) is None and filter_asset(context, image, name + "All", roi) is None:
            return None
    states = {}
    for name, roi in FILTER_STATES.items():
        on = filter_asset(context, image, name + "On", roi)
        off = filter_asset(context, image, name + "Off", roi)
        on_score = on.score if on is not None else 0.0
        off_score = off.score if off is not None else 0.0
        enabled = on_score > off_score
        winner = on if enabled else off
        if winner is None or winner.score < 0.94 or abs(on_score - off_score) < 0.012:
            return None
        states[name] = (enabled, winner.box)
    return states


@AgentServer.custom_recognition("CharacterRosterFilter")
class CharacterRosterFilter(CustomRecognition):
    def analyze(self, context, argv):
        mode = param_mode(argv.custom_recognition_param)
        catalog = mode in {"catalog", "catalog_confirm"}
        states = filter_snapshot(context, argv.image)
        if states is None:
            return None
        expected = {"Favorite": False, "SSR": True, "SR": False, "R": False, "N": False}
        wanted_sort = "Catalog" if catalog else "UltimateSort"
        other_sort = "UltimateSort" if catalog else "Catalog"
        expected[wanted_sort] = True
        confirming = mode in {"confirm", "catalog_confirm"}
        for name, enabled in expected.items():
            if states[name][0] != enabled:
                if not confirming:
                    return states[name][1]
                return None
        if confirming and not states[other_sort][0]:
            confirm = find_match(context, argv.image, "__CharacterRosterFilterConfirmButton")
            return confirm.box if confirm else None
        return None


def locate_cards(context: Context, image: np.ndarray) -> list[Card]:
    result = context.run_recognition_direct(
        JRecognitionType.TemplateMatch,
        JTemplateMatch(
            template=[f"{ASSETS}/SkillIconBright720.png", f"{ASSETS}/SkillIconDim720.png"],
            roi=(STRIP_LEFT, 604, STRIP_RIGHT - STRIP_LEFT, 29),
            threshold=[0.89],
        ),
        image,
    )
    if result is None:
        return []

    icons: list[int] = []
    for match in sorted(result.filtered_results, key=lambda item: item.score, reverse=True):
        x, y, _, _ = map(int, match.box)
        if 605 <= y <= 609 and not any(abs(x - other) < 8 for other in icons):
            icons.append(x)
    icons.sort()
    if any(abs(right - left - CARD_PITCH) > 3 for left, right in zip(icons, icons[1:])):
        return []

    # A strip near the centre of each card remains visible on some clipped cards.
    # Match it independently of the selection border, lock badge and skill numeral.
    return [
        Card(
            x,
            tuple(image[654:715:4, x + offset : x + offset + 21 : 3].astype(np.int16) for offset in (-1, 0, 1)),
        )
        for x in icons
    ]


def same_card(first: Card, second: Card) -> bool:
    return min(float(np.abs(first.portrait[1] - sample).mean()) for sample in second.portrait) < 10


def same_view(first: Page, second: Page) -> bool:
    return len(first.cards) == len(second.cards) and all(
        abs(a.icon_x - b.icon_x) <= 1 and same_card(a, b) for a, b in zip(first.cards, second.cards)
    )


def page_offset(first: Page, second: Page, moving_right: bool = False) -> int | None:
    """Return the new first card's list offset relative to the old first card."""
    offsets = []
    # For forward paging, an earlier card can reappear only while selecting or settling.
    for offset in range(0 if moving_right else 1 - len(second.cards), len(first.cards)):
        overlap = range(max(0, offset), min(len(first.cards), len(second.cards) + offset))
        pairs = [(first.cards[i], second.cards[i - offset]) for i in overlap]
        shift = pairs[0][1].icon_x - pairs[0][0].icon_x
        if moving_right and shift > 2:
            continue
        if all(abs(b.icon_x - a.icon_x - shift) <= 3 and same_card(a, b) for a, b in pairs):
            offsets.append((len(pairs), offset))
    offsets.sort(reverse=True)
    if not offsets or (len(offsets) > 1 and offsets[0][0] == offsets[1][0]):
        return None
    return offsets[0][1]


def selected(page: Page, card: Card) -> bool:
    # After a forward swipe the selected card can straddle the left edge.
    left = max(STRIP_LEFT, card.left + 12)
    right = card.left + CARD_WIDTH - 12
    if right - left < 32 or right > STRIP_RIGHT:
        return False
    top = page.image[598:603, left:right].astype(np.int16)
    bottom = page.image[918:923, left:right].astype(np.int16)
    # Maa screenshots are BGR. Interior coverage avoids rounded corners and edge clipping.
    cyan = (np.abs(top - (235, 233, 129)) <= 24).all(axis=2)
    violet = (np.abs(bottom - (223, 146, 189)) <= 24).all(axis=2)
    return bool(cyan.mean(axis=1).max() >= 0.85 and violet.mean(axis=1).max() >= 0.85)


def read_name(context: Context, image: np.ndarray, *, whole_line: bool = False) -> str | None:
    result = context.run_recognition_direct(
        JRecognitionType.OCR,
        JOCR(roi=(67, 983, 488, 56) if whole_line else NAME_ROI, threshold=0.60, only_rec=whole_line),
        image,
    )
    if result is None or not result.hit:
        return None
    words = sorted(result.filtered_results, key=lambda item: item.box[0])
    name = " ".join(" ".join(word.text.split()) for word in words).strip()
    return name if any(char.isalpha() for char in name) else None


ULTIMATE_VARIANTS = {
    4: ("", "Bright", "Alternate", "Pale"),
    5: ("", "Bright", "Alternate"),
}


def level_scores(context: Context, page: Page, card: Card) -> tuple[float, ...]:
    """Return the best visual score for each Roman numeral I through V."""
    scores = [0.0] * 5
    roi = (card.icon_x + 22, 605, 28, 26)
    if roi[0] + roi[2] > STRIP_RIGHT:
        return tuple(scores)
    for level in range(1, 6):
        result = context.run_recognition_direct(
            JRecognitionType.TemplateMatch,
            JTemplateMatch(
                template=[f"{ASSETS}/Ultimate{level}{suffix}720.png" for suffix in ULTIMATE_VARIANTS.get(level, ("",))],
                roi=roi,
                threshold=[0.55],
                order_by="Score",
                green_mask=True,
            ),
            page.image,
        )
        if result is not None and result.hit and result.best_result is not None:
            scores[level - 1] = float(result.best_result.score)
    return tuple(scores)


def read_level(context: Context, page: Page, card: Card) -> int | None:
    scores = level_scores(context, page, card)
    ranked = sorted(enumerate(scores, 1), key=lambda item: item[1], reverse=True)
    if ranked[0][1] >= 0.73 and (len(ranked) == 1 or ranked[0][1] - ranked[1][1] >= 0.03):
        return ranked[0][0]
    return None


def infer_level_groups(scores: list[tuple[float, ...]]) -> list[int]:
    """Infer the five sorted level groups while retaining visual evidence."""
    if not scores:
        return []
    count = len(scores)
    costs = [[1.0 - min(1.0, max(0.0, score)) for score in row] for row in scores]

    def best_order(non_increasing: bool):
        dp = [[0.0] * 5 for _ in range(count)]
        back = [[-1] * 5 for _ in range(count)]
        dp[0] = costs[0][:]
        for index in range(1, count):
            for level in range(5):
                candidates = range(level + 1) if non_increasing else range(level, 5)
                previous = min(candidates, key=lambda item: dp[index - 1][item])
                dp[index][level] = dp[index - 1][previous] + costs[index][level]
                back[index][level] = previous
        level = min(range(5), key=lambda item: dp[-1][item])
        total = dp[-1][level]
        result = [0] * count
        for index in range(count - 1, -1, -1):
            result[index] = level + 1
            if index:
                level = back[index][level]
        return total, result

    descending = best_order(True)
    ascending = best_order(False)
    # The normal list sorts 必杀技Lv descending. Ascending is accepted so a
    # user who changed the arrow before running the task is not forced to reset it.
    return descending[1] if descending[0] <= ascending[0] else ascending[1]


class RosterScan:
    def __init__(self, context: Context, *, catalog: bool = False):
        self.context = context
        self.controller = context.tasker.controller
        self.entries: list[dict] = []
        self.catalog = catalog
        self.seen_ids: set[int] = set()
        self.level_scores: list[tuple[float, ...]] = []

    def check_running(self) -> None:
        if self.context.tasker.stopping:
            raise ScanError("任务已停止")

    def stable_page(self, *, previous: Page | None = None, target: int | None = None) -> Page:
        deadline = time.monotonic() + 3.5
        last = None
        while time.monotonic() < deadline:
            self.check_running()
            capture = self.controller.post_screencap().wait()
            image = capture.get() if capture.succeeded else None
            if image is not None and roster_visible(self.context, image):
                cards = locate_cards(self.context, image)
                if cards:
                    current = Page(image, cards)
                    if last and same_view(last, current):
                        if previous is None or target is None:
                            return current
                        offset = page_offset(previous, current)
                        if offset is not None and 0 <= target - offset < len(cards):
                            if selected(current, cards[target - offset]):
                                return current
                    last = current
                else:
                    last = None
            else:
                last = None
            time.sleep(0.14)
        raise ScanError("无法确认选中边框" if target is not None else "无法确认角色卡条已稳定")

    def swipe(self, page: Page, *, forward: bool, short: bool = False) -> Page:
        self.check_running()
        if forward:
            begin = min(632, page.cards[-1].icon_x + 14)
            anchor = next((card for card in reversed(page.cards) if card.fully_visible), page.cards[-1])
            distance = min(250 if short else 424, max(80, anchor.icon_x - 86))
            end = max(77, begin - distance)
            duration = 930
        else:
            begin = max(78, page.cards[0].icon_x - 10)
            end = 639
            duration = 570
        result = self.context.run_action_direct(
            JActionType.Swipe,
            JSwipe(begin=(begin, 687), end=[(end, 687)], duration=[duration], end_hold=[160]),
        )
        if result is None or not result.success:
            raise ScanError("滑动未成功发送")
        return self.stable_page()

    def rewind(self) -> Page:
        page = self.stable_page()
        stationary = 0
        for _ in range(MAX_SWIPES):
            new = self.swipe(page, forward=False)
            stationary = stationary + 1 if same_view(page, new) else 0
            if stationary == 2 and new.cards[0].fully_visible:
                return new
            page = new
        raise ScanError("超过滑动上限，未确认卡池起点")

    def read_card(self, page: Page, index: int) -> tuple[Page, int]:
        self.check_running()
        card = page.cards[index]
        if not selected(page, card):
            click_x = (max(STRIP_LEFT, card.left) + card.left + CARD_WIDTH) // 2
            if not click_point(self.context, (click_x, 687)):
                raise ScanError("选卡点击未成功发送")
            current = self.stable_page(previous=page, target=index)
        else:
            current = page

        readings: list[tuple[str, ...]] = []
        votes: dict[int, list[tuple[int, str]]] = {}
        scores = [0.0] * 5
        last_offset = 0
        for attempt in range(MAX_CARD_READS):
            offset = page_offset(page, current)
            if offset is None or not 0 <= index - offset < len(current.cards):
                raise ScanError("选卡后无法衔接原位置")
            last_offset = offset
            candidate = current.cards[index - offset]
            names, vote = self.read_name_vote(current.image)
            readings.append(names)
            if vote is not None:
                card_id, distance, label = vote
                votes.setdefault(card_id, []).append((distance, label))
            if not self.catalog:
                scores = [max(old, new) for old, new in zip(scores, level_scores(self.context, current, candidate))]
            if attempt + 1 >= INITIAL_CARD_READS:
                confirmed_id = self.confirm_name_id(votes)
                if confirmed_id is not None:
                    evidence = votes[confirmed_id]
                    exact_names = [label for distance, label in evidence if distance == 0]
                    # Give fuzzy repeats the remaining reads to resolve to a different ID.
                    repeat = confirmed_id in self.seen_ids
                    if not repeat or len(exact_names) >= 2 or attempt + 1 == MAX_CARD_READS:
                        confirmed_name = exact_names[0] if exact_names else SSR[confirmed_id]["sc"]
                        if not repeat and len(exact_names) < 2:
                            print(
                                f"[扫描角色卡池] 第{len(self.entries) + 1}张通过编辑距离复核为"
                                f"{confirmed_name}（ID {confirmed_id}），OCR={readings!r}，"
                                f"匹配距离={[distance for distance, _ in evidence]}。",
                                flush=True,
                            )
                        self.record(confirmed_name, confirmed_id, tuple(scores) if not self.catalog else None)
                        return current, last_offset
            if attempt + 1 < MAX_CARD_READS:
                current = self.stable_page(previous=page, target=index)

        candidates: dict[str, tuple[int, str]] = {}
        for names in readings:
            for key, label in {name_key(label): label for label in names}.items():
                count, first = candidates.get(key, (0, label))
                candidates[key] = count + 1, first
        label = max(candidates.values(), key=lambda candidate: candidate[0])[1] if candidates else "未读到名称"
        distances = {card_id: [distance for distance, _ in evidence] for card_id, evidence in votes.items()}
        print(
            f"[扫描角色卡池] 第{len(self.entries) + 1}张名称未确认，继续扫描。"
            f"OCR={readings!r}，候选ID与匹配距离={distances}。",
            flush=True,
        )
        self.record(
            label, None, tuple(scores) if not self.catalog else None,
            ocr_candidates=list(dict.fromkeys(name for names in readings for name in names)),
        )
        return current, last_offset

    def read_name_vote(self, image: np.ndarray) -> tuple[tuple[str, ...], tuple[int, int, str] | None]:
        names: list[str] = []
        matches: list[tuple[int, int, str]] = []
        for whole_line in (False, True):
            name = read_name(self.context, image, whole_line=whole_line)
            if not name or name in names:
                continue
            names.append(name)
            match = match_character(name)
            if match is not None:
                card_id, distance = match
                if distance == 0:
                    return tuple(names), (card_id, distance, name)
                matches.append((card_id, distance, name))
        if matches:
            best = min(matches, key=lambda entry: entry[1])
            if all(card_id == best[0] or distance > best[1] for card_id, distance, _ in matches):
                return tuple(names), best
        return tuple(names), None

    @staticmethod
    def confirm_name_id(votes: dict[int, list[tuple[int, str]]]) -> int | None:
        ranks = {}
        for card_id, evidence in votes.items():
            exact = sum(distance == 0 for distance, _ in evidence)
            # Fuzzy votes never resolve a tie between exact readings of different IDs.
            ranks[card_id] = exact, 0 if exact else len(evidence)
        if not ranks:
            return None
        best = max(ranks.values())
        winners = [card_id for card_id, rank in ranks.items() if rank == best]
        if len(winners) == 1 and len(votes[winners[0]]) >= 2:
            return winners[0]
        return None

    def record(
        self,
        name: str,
        card_id: int | None,
        scores: tuple[float, ...] | None,
        *,
        ocr_candidates: list[str] | None = None,
    ) -> None:
        if card_id in self.seen_ids:
            print(f"[扫描角色卡池] 跳过已读取角色 {name}（ID {card_id}）。", flush=True)
            return
        if card_id is not None:
            self.seen_ids.add(card_id)
        entry = {"name": name, "id": card_id}
        if ocr_candidates is not None:
            entry["ocr_candidates"] = ocr_candidates
        if not self.catalog:
            entry["ultimate_level"] = None
            self.level_scores.append(scores or (0.0,) * 5)
        self.entries.append(entry)
        if len(self.entries) % 20 == 0:
            print(f"[扫描角色卡池] 已读取 {len(self.entries)} 张角色卡。", flush=True)

    def resolve_levels(self) -> None:
        if self.catalog:
            return
        peaks = [max(row) for row in self.level_scores]
        if sum(score >= 0.73 for score in peaks) < max(1, len(peaks) // 2):
            raise ScanError("必杀技数字的实图证据不足")
        levels = infer_level_groups(self.level_scores)
        if len(levels) != len(self.entries):
            raise ScanError("等级结果数量与角色卡不一致")
        for entry, level in zip(self.entries, levels):
            entry["ultimate_level"] = level
        counts = {level: levels.count(level) for level in range(5, 0, -1) if level in levels}
        print(f"[扫描角色卡池] 必杀技等级分组：{counts}", flush=True)

    def scan(self) -> None:
        page = self.rewind()
        print("[扫描角色卡池] 已定位列表起点，开始逐张读取。", flush=True)
        # The cursor advances even when a repeated ID adds no export row.
        index = stationary = 0
        for _ in range(MAX_SWIPES):
            while index < len(page.cards):
                # Left-clipped cards still show the numeral. Defer only the right edge.
                if page.cards[index].left + CARD_WIDTH > STRIP_RIGHT + 2:
                    break
                page, offset = self.read_card(page, index)
                index = index - offset + 1

            new = self.swipe(page, forward=True, short=stationary > 0)
            if same_view(page, new):
                stationary += 1
                if stationary >= 2:
                    if self.entries and index == len(new.cards) and new.cards[-1].fully_visible:
                        self.resolve_levels()
                        return
                    raise ScanError("列表无法继续滑动，但尾部卡片未能全部读完")
            else:
                offset = page_offset(page, new, moving_right=True)
                if offset is not None and offset <= index:
                    index -= offset
                else:
                    # Even a selected card may be new. Read from the left and let
                    # confirmed IDs handle any repeats instead of guessing a gap.
                    index = 0
                    print(
                        f"[扫描角色卡池] 未匹配到翻页重叠，已记录 {len(self.entries)} 张，从左侧继续读取。",
                        flush=True,
                    )
                stationary = 0
            page = new
        raise ScanError("超过滑动上限，未确认卡池末尾")

    def export(self, scan_id: str | None = None, result_key: str | None = None) -> tuple[Path, Path | None]:
        self.check_running()
        directory = (Path.cwd() / "config" / "character-roster").resolve()
        directory.mkdir(parents=True, exist_ok=True)
        now = datetime.now().astimezone()
        stamp = now.strftime("%Y%m%d-%H%M%S")
        unrecognized = [row["name"] for row in self.entries if row["id"] is None]
        if self.catalog:
            rows = [dict(row, position=i) for i, row in enumerate(self.entries, 1)]
            self.write_file(directory / f"catalog-observation-{stamp}.json", rows)
            if (
                unrecognized
                or self.seen_ids != SSR.keys()
                or len(rows) != len(SSR)
                or rows[0]["id"] != 10001
                or rows[-1]["id"] != 10221
            ):
                raise ScanError(f"图鉴核对未完成：识别 {len(rows)}/{len(SSR)} 张，未匹配 {unrecognized}")
            destination = directory / "catalog-order.json"
            self.write_file(destination, {"tenkaassist_revision": CATALOG["tenkaassist_revision"], "characters": rows})
            return destination, None

        destination = directory / f"roster-{stamp}-{scan_id or uuid4().hex[:8]}.json"
        self.write_file(destination, self.entries)
        exportable = [row for row in self.entries if row["id"] is not None and row["ultimate_level"] is not None]
        code_file = code = url = None
        if exportable:
            code_file = destination.with_suffix(".tenkaassist.txt")
            code = import_code(exportable)
            url = make_url(exportable)
            self.write_file(code_file, code, is_code=True)
            self.write_file(destination.with_suffix(".make-url.txt"), url, is_code=True)
        if len(exportable) < len(self.entries):
            print(
                f"[扫描角色卡池] 共有{len(self.entries)}张卡，可导入{len(exportable)}张。"
                "未确认的名称或等级已保存在 JSON 中。",
                flush=True,
            )
        if result_key is not None:
            self.check_running()
            # Publish the whole result with one atomic replacement. A failed or
            # cancelled traversal leaves the previous complete result intact.
            self.write_file(directory / f"latest-{result_key}.json", {
                "scan_id": scan_id,
                "scanned_at": now.isoformat(timespec="seconds"),
                "cards": self.entries,
                "import_code": code,
                "make_url": url,
            })
        return destination, code_file

    @staticmethod
    def write_file(destination: Path, data, *, is_code: bool = False) -> None:
        temporary = None
        try:
            with NamedTemporaryFile(
                mode="w", encoding="utf-8", newline="\n", dir=destination.parent, delete=False
            ) as stream:
                temporary = Path(stream.name)
                if is_code:
                    stream.write(data)
                else:
                    json.dump(data, stream, ensure_ascii=False, indent=4)
                stream.write("\n")
            temporary.replace(destination)
        finally:
            if temporary is not None:
                temporary.unlink(missing_ok=True)


@AgentServer.custom_action("ScanCharacterRoster")
class ScanCharacterRoster(CustomAction):
    def run(self, context, argv):
        raw = argv.custom_action_param
        param = safe_json_loads(raw, {}) if isinstance(raw, str) else raw
        # 保留 catalog 分支及 Interface 中的图鉴校准覆盖。维护者用它从全 SSR 账号
        # 采集实机图鉴顺序，核对角色位置与 TenkaAssist ID。桌面入口固定为 ultimate。
        scan = RosterScan(context, catalog=param_mode(param) == "catalog")
        try:
            scan_id = param.get("scan_id") if isinstance(param, dict) else None
            if scan_id is not None:
                if not isinstance(scan_id, str) or UUID(scan_id).hex != scan_id:
                    raise ScanError("无效的扫描编号")
            result_key = param.get("result_key") if isinstance(param, dict) else None
            if result_key is not None and (
                not isinstance(result_key, str) or re.fullmatch(r"[0-9a-f]{64}", result_key) is None or scan_id is None
            ):
                raise ScanError("无效的结果存储标识")
            scan.scan()
            path, code = scan.export(scan_id, result_key)
        except Exception as error:
            print(f"[扫描角色卡池] 在确认 {len(scan.entries)} 张卡后停止：{error}。", flush=True)
            return False
        print(f"[扫描角色卡池] 已导出 {len(scan.entries)} 张角色卡：{path}", flush=True)
        if code is not None:
            print(f"[扫描角色卡池] TenkaAssist 导入码：{code}", flush=True)
        return True
