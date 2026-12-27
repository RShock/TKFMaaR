"""Shop ledger. No Maa callbacks, image recognition or input in this module."""

from dataclasses import dataclass, field


MAX_DOWN_SCROLLS = 2
MAX_PURCHASE_ATTEMPTS = 3
PURCHASE_RETRY_INTERVAL = 2.0
SHOP_NAMES = {"exchange": "交易所", "guild": "协会商店"}


@dataclass
class ShopScan:
    position: int = 0
    empty_scrolls: int = 0
    has_targets: bool = False
    reported_sold_out: set[tuple[int, str]] = field(default_factory=set)
    handled: set[tuple[str, int, str]] = field(default_factory=set)
    opened: set[tuple[int, str]] = field(default_factory=set)

    @property
    def can_scroll(self) -> bool:
        return self.has_targets and self.position < MAX_DOWN_SCROLLS

    def record_scroll(self) -> bool:
        if not self.can_scroll:
            return False
        self.position += 1
        self.empty_scrolls += 1
        return True

    def progress(self) -> dict:
        return {"position": self.position, "empty_scrolls": self.empty_scrolls, "scroll_limit": MAX_DOWN_SCROLLS}

    def visited(self, node: str, slot: str) -> bool:
        return (self.position, slot) in self.opened or (node, self.position, slot) in self.handled


@dataclass
class Purchase:
    shop_id: str
    node: str
    target: str
    position: int
    slot: str
    attempts: int = 0
    retry_after: float = 0.0

    def blocked_reason(self, now: float) -> str | None:
        if self.attempts >= MAX_PURCHASE_ATTEMPTS:
            return "purchase_attempt_limit_reached"
        if now < self.retry_after:
            return "waiting_for_purchase_result"
        return None

    def record_click(self, now: float) -> bool:
        if self.blocked_reason(now):
            return False
        self.attempts += 1
        self.retry_after = now + PURCHASE_RETRY_INTERVAL
        return True

    def can_check_list(self, now: float) -> bool:
        # Even the last allowed click can return directly to the list.
        return self.attempts > 0 and now >= self.retry_after


@dataclass
class ShopSession:
    scans: dict[str, ShopScan] = field(default_factory=lambda: {key: ShopScan() for key in SHOP_NAMES})
    pending: Purchase | None = None

    def mark_opened(self) -> bool:
        item = self.pending
        if item is None:
            return False
        scan = self.scans[item.shop_id]
        scan.handled.add((item.node, item.position, item.slot))
        scan.opened.add((item.position, item.slot))
        return True

    def finish(self, *, confirmed: bool) -> None:
        item = self.pending
        if item is None:
            return
        scan = self.scans[item.shop_id]
        scan.handled.add((item.node, item.position, item.slot))
        if confirmed:
            scan.empty_scrolls = 0
        self.pending = None
