"""TenkaAssist SSR identities, clipboard format and team builder links."""

import json
import unicodedata
from functools import lru_cache
from pathlib import Path
from urllib.parse import urlencode

ALPHABET = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ_!"
MAX_NAME_EDIT_DISTANCE = 3


def name_key(name: str) -> str:
    return "".join(char for char in unicodedata.normalize("NFKC", name).casefold() if char.isalnum())


CATALOG = json.loads(Path(__file__).with_name("tenkaassist_ssr.json").read_text(encoding="utf-8"))
SSR = {row["id"]: row for row in CATALOG["characters"]}
if len(SSR) != 192 or len(SSR) != len(CATALOG["characters"]):
    raise RuntimeError("TenkaAssist SSR 参考表必须包含 192 个唯一角色")
if min(SSR) != 10001 or max(SSR) != 10221:
    raise RuntimeError("TenkaAssist SSR 参考表首尾 ID 不符合预期")
_name_ids: dict[str, set[int]] = {}
_canonical_name_ids: dict[str, set[int]] = {}
for card_id, row in SSR.items():
    for name in (row["sc"], row["tc"]):
        key = name_key(name)
        _canonical_name_ids.setdefault(key, set()).add(card_id)
        _name_ids.setdefault(key, set()).add(card_id)
    for name in row.get("observed_ocr_aliases", []):
        _name_ids.setdefault(name_key(name), set()).add(card_id)


def character_id(name: str) -> int | None:
    ids = _name_ids.get(name_key(name), set())
    return next(iter(ids)) if len(ids) == 1 else None


def _edit_distance(left: str, right: str) -> int:
    previous = list(range(len(right) + 1))
    for index, char in enumerate(left, 1):
        current = [index]
        for column, other in enumerate(right, 1):
            if char == other:
                current.append(previous[column - 1])
            else:
                # Replacement is one deletion and one insertion.
                current.append(min(previous[column], current[-1]) + 1)
        previous = current
    return previous[-1]


@lru_cache(maxsize=1024)
def _match_name_key(key: str) -> tuple[int, int] | None:
    exact = _name_ids.get(key)
    if exact:
        return (next(iter(exact)), 0) if len(exact) == 1 else None
    if not key:
        return None

    best_distance = MAX_NAME_EDIT_DISTANCE
    best_ids: set[int] = set()
    for candidate, ids in _canonical_name_ids.items():
        if abs(len(candidate) - len(key)) > best_distance:
            continue
        distance = _edit_distance(key, candidate)
        if distance < best_distance:
            best_ids.clear()
            best_distance = distance
        if distance == best_distance:
            best_ids.update(ids)
    if len(best_ids) == 1:
        return next(iter(best_ids)), best_distance
    return None


def match_character(name: str) -> tuple[int, int] | None:
    """Find the unique closest catalog ID and its normalized insertion/deletion distance."""
    return _match_name_key(name_key(name))


def radix64(decimal_digits: str) -> str:
    value = int(decimal_digits)
    digits = []
    while value:
        value, digit = divmod(value, len(ALPHABET))
        digits.append(ALPHABET[digit])
    return "".join(reversed(digits)) or "0"


def roster_columns(cards: list[dict]) -> tuple[list[int], list[int]]:
    ids = [row["id"] for row in cards]
    levels = [row["ultimate_level"] for row in cards]
    if not ids or len(ids) != len(set(ids)) or any(card_id not in SSR for card_id in ids):
        raise ValueError("导入需要唯一且已核对的 SSR ID")
    if any(type(level) is not int or not 1 <= level <= 5 for level in levels):
        raise ValueError("导入需要 1–5 级的必杀技数据")
    return ids, levels


def import_code(cards: list[dict]) -> str:
    ids, levels = roster_columns(cards)
    serial_ids = "10" + "".join(f"{card_id - 10000:03d}" for card_id in ids)
    serial_levels = "".join(map(str, levels))
    return f"{radix64(serial_ids)}:{radix64(serial_levels)}"


def make_url(cards: list[dict]) -> str:
    ids, levels = roster_columns(cards)
    query = urlencode(
        {
            "hpUp": 30,
            "fit13t": -1,
            "list": ",".join(map(str, ids)),
            "bond": ",".join(map(str, levels)),
            "bossEl": "none",
            "options": "0,0,0,0,0,0,0,0",
            "hitAll": "true",
            "elv": "false",
        },
        safe=",",
    )
    return f"https://inittt.github.io/tenkaassist/make/?{query}"
