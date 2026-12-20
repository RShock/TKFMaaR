"""Resolve the highest unlocked card on the same row as a room or a saved short selection."""

import numpy as np

from bootstrap import configure_runtime

configure_runtime()

from maa.agent.agent_server import AgentServer
from maa.custom_recognition import CustomRecognition

from common import param_mode
from maa_ops import box_center, find_match


def _purple(image, box):
    x, y, w, h = map(int, box)
    # An unselected or locked card can have similar edges, but no purple fill.
    b, g, r = np.moveaxis(image[y : y + h, x : x + w, :3].astype(np.int16), -1, 0)
    return np.count_nonzero((b > g + 35) & (b > r + 20) & (r > g + 4)) > w * h * 0.30


def _bright(image, box):
    x, y, w, h = map(int, box)
    light = np.min(image[y : y + h, x : x + w, :3], axis=2) > 175
    return np.count_nonzero(light) >= w * h * 0.45


def _locked(image, box):
    x, y, w, h = map(int, box)
    patch = image[y : y + h, x : x + w, :3]
    return np.count_nonzero(np.max(patch, axis=2) < 155) >= w * h * 0.85 and not _purple(image, box)


def _limited_card(context, image, row, *, selected=False):
    # Unlocked cards sort highest first. Locked tiers stay at the right in ascending order.
    # A miss on the full-level template alone must never authorize a shorter dispatch.
    top, bottom = max(215, row - 52), min(765, row + 52)
    if bottom - top < 57:
        return None
    locked = find_match(context, image, "__DailyDispatchHours22Label", [460, top, 116, bottom - top])
    if not locked or not _locked(image, locked.box):
        return None
    x, y, w, h = map(int, locked.box)
    first = (x - 315, y, w, h)
    expected_color = _purple if selected else _bright
    if not expected_color(image, first):
        return None
    hours = 6
    for offset, tier in ((210, 9), (105, 12)):
        box = (x - offset, y, w, h)
        if _locked(image, box):
            continue
        if not (_bright(image, box) or (not selected and _purple(image, box))):
            return None
        if tier == 12 and hours != 9:
            return None
        hours = tier
    # White lettering on purple has the opposite contrast to the unselected labels.
    frame = image
    if selected:
        frame = image.copy()
        frame[y - 5 : y + h + 5, 145:261] = 255 - image[y - 5 : y + h + 5, 145:261]
    card = find_match(context, frame, f"__DailyDispatchHours{hours}Label", [145, y - 5, 116, h + 10])
    if not card or abs(box_center(card.box)[0] - box_center(first)[0]) > 6:
        return None
    return CustomRecognition.AnalyzeResult(
        box=tuple(card.box), detail={"selected_hours" if selected else "hours": hours, "locked_22": True}
    )


@AgentServer.custom_recognition("DailyDispatchHours")
class DailyDispatchHours(CustomRecognition):
    def analyze(self, context, argv):
        try:
            image = argv.image
            mode = param_mode(argv.custom_recognition_param)
            if mode == "selected":
                card = find_match(context, image, "__DailyDispatchPurple22")
                if not card or not _purple(image, card.box):
                    clock = find_match(context, image, "__DailyDispatchShortSelectedClock", [150, 215, 52, 550])
                    if clock and _purple(image, clock.box):
                        limited = _limited_card(context, image, box_center(clock.box)[1] - 10, selected=True)
                        if limited is not None:
                            return limited
                    return self._miss("highest_tier_not_confirmed")
                return CustomRecognition.AnalyzeResult(box=tuple(card.box), detail={"selected_hours": 22})
            if mode == "saved":
                anchor = find_match(context, image, "__DailyDispatchShortSelectedClock", [253, 215, 310, 550])
                if not anchor or not _purple(image, anchor.box) or not find_match(context, image, "__DailyDispatchRoomSelected"):
                    return self._miss("no_saved_short_selection")
                # The clock is slightly below the card center on every tier.
                row = box_center(anchor.box)[1] - 10
            elif mode in ("Bedroom", "Dungeon", "Training", "TreasureVault", "SealRoom"):
                anchor = find_match(context, image, "__DailyDispatchTitle" + mode)
                if not anchor:
                    return self._miss("room_not_found")
                row = box_center(anchor.box)[1] + 120
            else:
                return self._miss("invalid_room")

            # Only search the first column of this row. Never click a title offset.
            top, bottom = max(215, row - 62), min(765, row + 62)
            if bottom - top < 73:
                return self._miss("row_clipped")
            card = find_match(context, image, "__DailyDispatchHours22Available", [145, top, 116, bottom - top])
            if card and _bright(image, card.box):
                return CustomRecognition.AnalyzeResult(box=tuple(card.box), detail={"room": mode, "hours": 22})
            limited = _limited_card(context, image, row)
            if limited is not None:
                return limited
            return self._miss("highest_unlocked_card_unknown")
        except Exception as error:
            return self._miss("dispatch_hours_unavailable", error=str(error))

    @staticmethod
    def _miss(reason, **detail):
        return CustomRecognition.AnalyzeResult(box=None, detail={"reason": reason, **detail})
