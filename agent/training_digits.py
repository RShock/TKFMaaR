"""Right-aligned inventory glyphs on the training item bar (720 x 1280)."""

import struct
import time
import zlib
from dataclasses import dataclass
from pathlib import Path

import numpy as np
from maa.pipeline import JTemplateMatch


ASSETS = "DailyTraining/Digits"
CUTOFFS = (175, 195)
VARIANTS = {"0": 3, "1": 2, "2": 3, "3": 3, "4": 3, "5": 2, "6": 3, "7": 3, "8": 2, "9": 3}
SYMBOLS = {",": "Comma", "∞": "Infinity"}
ROW_HEIGHT = 22
ROW_PITCH = 32


@dataclass(frozen=True)
class Glyph:
    left: int
    right: int
    top: int
    bottom: int
    kind: str


def stock_row(image, x, shift):
    top = 1138 + shift
    if top < 0 or top + ROW_HEIGHT > image.shape[0] or x < 42 or x + 46 > image.shape[1]:
        return None
    return image[top:top + ROW_HEIGHT, x - 42:x + 46]


def save_stock_sample(row, tab, index):
    return save_item_sample(row, tab, index, "Stock")


def save_item_sample(row, tab, index, kind):
    """Keep just the BGR diagnostic crop, not the full game screen."""
    def chunk(kind, payload):
        return struct.pack(">I", len(payload)) + kind + payload + struct.pack(">I", zlib.crc32(kind + payload))

    folder = Path("debug/on_error")
    folder.mkdir(parents=True, exist_ok=True)
    path = folder / f"Training{kind}-{time.time_ns()}-{tab}-{index + 1}.png"
    header = struct.pack(">2I5B", row.shape[1], row.shape[0], 8, 2, 0, 0, 0)
    rgb = b"".join(b"\0" + line[:, ::-1].tobytes() for line in row)
    path.write_bytes(
        b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(rgb)) + chunk(b"IEND", b"")
    )
    return path


def white_masks(row):
    low = row.min(axis=2)
    neutral = row.max(axis=2) - low <= 20
    return [(low >= cutoff) & neutral for cutoff in CUTOFFS]


def _split(mask):
    """Locate the entire line before matching. Never infer the digit count from OCR."""
    edges = np.diff(np.pad(mask.any(axis=0).astype(np.int8), 1))
    spans = zip(np.flatnonzero(edges == 1), np.flatnonzero(edges == -1))
    glyphs = []
    for left, right in spans:
        left, right = int(left), int(right)
        ys = np.flatnonzero(mask[:, left:right].any(axis=1))
        top, bottom = int(ys[0]), int(ys[-1]) + 1
        height, width = bottom - top, right - left
        if 11 <= height <= 18 and 4 <= width <= 13 and top > 0 and bottom < ROW_HEIGHT:
            kind = "digit"
        elif 3 <= height <= 7 and 1 <= width <= 5 and top >= 11 and bottom >= 17:
            kind = ","
        elif 5 <= height <= 10 and 14 <= width <= 21 and 2 <= top <= 9:
            kind = "∞"
        elif height <= 4 or (right <= 32 and top == 0 and height <= 10):
            # Tiny highlights beside the gift icon can be read as a leading dot.
            continue
        else:
            return []
        if glyphs:
            previous = glyphs[-1]
            if left - previous.right > 5:
                return []
            if kind == previous.kind == "digit" and max(abs(bottom - previous.bottom), abs(top - previous.top)) > 2:
                return []
        glyphs.append(Glyph(left, right, top, bottom, kind))
    if not glyphs or not 79 <= glyphs[-1].right <= 85 or glyphs[0].left < 3:
        return []
    kinds = "".join("d" if g.kind == "digit" else g.kind for g in glyphs)
    if kinds == "∞" or kinds in ("d", "dd", "ddd", "dddd", "ddddd", "d,ddd", "dd,ddd"):
        return glyphs
    return []


def _templates(char):
    name = SYMBOLS.get(char, char)
    paths = [f"{ASSETS}/{name}.png"]
    paths.extend(f"{ASSETS}/{name}_{i}.png" for i in range(2, VARIANTS.get(char, 1) + 1))
    return paths


def _rank(context, lines):
    # The same digit may occur many times. One Maa call per class covers all slots and both masks.
    sheet = np.zeros((ROW_PITCH * len(lines), 88, 3), dtype=np.uint8)
    kinds = set()
    scores = []
    for index, (_, _, mask, glyphs) in enumerate(lines):
        y = index * ROW_PITCH + 4
        scores.append([{} for _ in glyphs])
        for glyph in glyphs:
            kinds.add(glyph.kind)
            region = slice(glyph.left, glyph.right)
            sheet[y:y + ROW_HEIGHT, region] = mask[:, region, None] * 255
    classes = list(VARIANTS) if "digit" in kinds else []
    classes.extend(char for char in SYMBOLS if char in kinds)
    for char in classes:
        result = context.run_recognition_direct(
            "TemplateMatch", JTemplateMatch(template=_templates(char), threshold=[0.62], order_by="Score"), sheet
        )
        if result is None:
            # A missing class makes the runner-up margin unreliable.
            return []
        for hit in result.filtered_results:
            x, y, w, h = map(int, hit.box)
            index = (y + h // 2) // ROW_PITCH
            if not 0 <= index < len(lines):
                continue
            y -= index * ROW_PITCH + 4
            for glyph, group in zip(lines[index][3], scores[index]):
                if glyph.kind != ("digit" if char.isdigit() else char):
                    continue
                # Require the box to cover the whole glyph, not a similar stroke inside it.
                if max(abs(x + 1 - glyph.left), abs(x + w - 1 - glyph.right),
                       abs(y + 1 - glyph.top), abs(y + h - 1 - glyph.bottom)) <= 2:
                    group[char] = max(group.get(char, 0.0), float(hit.score))
                    break
    return scores


def _decode(groups, details):
    text = ""
    for group in groups:
        candidates = sorted(group.items(), key=lambda pair: pair[1], reverse=True)
        details.append([(char, round(score, 3)) for char, score in candidates[:2]])
        too_close = len(candidates) > 1 and candidates[0][1] - candidates[1][1] < 0.055
        if not candidates or candidates[0][1] < 0.80 or too_close:
            text += "?"
        else:
            text += candidates[0][0]
    if "?" in text or (len(text) > 1 and text.startswith("0")):
        return None
    return text


def read_stocks(context, image, shift, slots):
    """Fill per-slot diagnostics and return only complete, agreeing readings."""
    lines = []
    for index, x, diagnostics in slots:
        row = stock_row(image, x, shift)
        if row is None:
            continue
        diagnostics["逐位"] = {}
        for cutoff, mask in zip(CUTOFFS, white_masks(row)):
            glyphs = _split(mask)
            diagnostics["逐位"][cutoff] = {"范围": [(g.left, g.right) for g in glyphs], "候选": []}
            if glyphs:
                diagnostics["逐位"][cutoff]["位数"] = sum(g.kind == "digit" for g in glyphs)
                if glyphs[0].kind == "∞":
                    # Even an imperfect infinity glyph must never fall back to OCR as an 8.
                    diagnostics["无限"] = True
                lines.append((index, cutoff, mask, glyphs))
    if not lines:
        return {}
    by_slot = {index: diagnostics for index, _, diagnostics in slots}
    for (index, cutoff, _, _), groups in zip(lines, _rank(context, lines)):
        detail = by_slot[index]["逐位"][cutoff]
        detail["结果"] = _decode(groups, detail["候选"])
    stocks = {}
    for index, diagnostics in by_slot.items():
        first, second = [diagnostics.get("逐位", {}).get(c, {}).get("结果") for c in CUTOFFS]
        if diagnostics.get("无限"):
            continue
        if first and second:
            if first == second:
                stocks[index] = int(first.replace(",", ""))
            else:
                diagnostics["模板冲突"] = True
    return stocks
