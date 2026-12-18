"""Resolve the exact 22-hour card on the same row as a room or a saved short selection."""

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


@AgentServer.custom_recognition("DailyDispatchHours")
class DailyDispatchHours(CustomRecognition):
    def analyze(self, context, argv):
        try:
            image = argv.image
            mode = param_mode(argv.custom_recognition_param)
            if mode == "selected":
                card = find_match(context, image, "__DailyDispatchPurple22")
                if not card or not _purple(image, card.box):
                    return self._miss("22h_not_highlighted")
                return CustomRecognition.AnalyzeResult(box=tuple(card.box), detail={"selected_hours": 22})
            if mode == "saved":
                anchor = find_match(context, image, "__DailyDispatchShortSelectedClock")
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
            if not card:
                return self._miss("no_available_22h_card")
            x, y, w, h = map(int, card.box)
            light = np.min(image[y : y + h, x : x + w, :3], axis=2) > 175
            if np.count_nonzero(light) < w * h * 0.45:
                return self._miss("22h_card_dimmed")
            return CustomRecognition.AnalyzeResult(box=(x, y, w, h), detail={"room": mode, "hours": 22})
        except Exception as error:
            return self._miss("dispatch_hours_unavailable", error=str(error))

    @staticmethod
    def _miss(reason, **detail):
        return CustomRecognition.AnalyzeResult(box=None, detail={"reason": reason, **detail})
