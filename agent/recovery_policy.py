"""Recovery policy: no controller, sleeps or anchor writes. Times use the monotonic clock."""

from dataclasses import dataclass, field
from enum import Enum, auto

from common import StableRead


COMMON_RECOVERY_LIMIT = 4
NO_RECOVERY_TARGET = "unrecognized"
LOGIN_RECOVERY_LIMIT = 2
LOGIN_RECOVERY_SECONDS = 90
LOADING_WAIT_SECONDS = 60
RESOURCE_WAIT_SECONDS = 20 * 60
LOADING_CLEAR_SECONDS = 0.5


@dataclass(frozen=True)
class RecoveryBudget:
    used: int = 0
    previous: str = ""

    @classmethod
    def parse(cls, value):
        if not value:
            return cls()
        used, previous = value.split(":", 1)
        if not used.isdecimal() or not 0 <= int(used) <= COMMON_RECOVERY_LIMIT:
            raise ValueError("无效的恢复计数")
        return cls(int(used), previous)

    def encode(self):
        return f"{self.used}:{self.previous}"

    @property
    def can_reobserve(self):
        # Keep one miss for the Pipeline's terminal failure edge.
        return self.used < COMMON_RECOVERY_LIMIT - 1

    def advance(self, target, mode):
        if mode == "reobserve" and not self.can_reobserve:
            return None
        stalled = target == NO_RECOVERY_TARGET or target == self.previous
        if stalled and self.used >= COMMON_RECOVERY_LIMIT:
            return None
        return RecoveryBudget(self.used + int(stalled), target)


@dataclass
class LoginRecovery:
    deadline: float | None
    pending: str | None
    monthly_attempts: int = 0

    def active(self, now):
        return self.deadline is not None and now < self.deadline

    def finish(self, now, *, member):
        # Member verification has a separate manual wait and homepage guard.
        if self.deadline is None or (not member and not self.active(now)):
            return False
        self.deadline = None
        return True

    def confirms(self, pending):
        return bool(pending and self.deadline is None and self.pending == pending)


class LoadFrame(Enum):
    UNKNOWN = auto()
    LOADING = auto()
    RESOURCE = auto()
    CLEAR = auto()


@dataclass
class LoadingWindow:
    started: float
    login_deadline: float | None = None
    extended: bool = False
    clear_read: StableRead = field(default_factory=StableRead)

    @property
    def deadline(self):
        if self.login_deadline is not None:
            return min(self.started + LOADING_WAIT_SECONDS, self.login_deadline)
        return self.started + (RESOURCE_WAIT_SECONDS if self.extended else LOADING_WAIT_SECONDS)

    def cleared(self, frame, now):
        # Never renew an expired deadline, even if OCR returned with a resource hit.
        if now >= self.deadline:
            return False
        if frame is LoadFrame.RESOURCE and self.login_deadline is None:
            self.extended = True
        if frame is not LoadFrame.CLEAR:
            self.clear_read.reset()
            return False
        return self.clear_read.observe(frame, now, seconds=LOADING_CLEAR_SECONDS)
