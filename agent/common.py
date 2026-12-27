"""Small, framework-independent helpers shared by Agent callbacks."""

import json
from dataclasses import dataclass
from typing import Generic, TypeVar


Session = TypeVar("Session")


class ControllerSessions(Generic[Session]):
    """One ledger per controller and business. Reads never grant a fresh budget."""

    def __init__(self):
        self._entries: dict[str, Session] = {}

    @staticmethod
    def _key(context) -> str:
        key = context.tasker.controller.uuid
        if not key:
            raise ValueError("无法确定控制器，拒绝读写任务会话")
        return key

    def start(self, context, session: Session) -> Session:
        self._entries[self._key(context)] = session
        return session

    def get(self, context) -> Session | None:
        return self._entries.get(self._key(context))

    def require(self, context) -> Session:
        session = self.get(context)
        if session is None:
            raise RuntimeError("当前控制器尚未初始化任务会话")
        return session


@dataclass
class StableRead:
    """Count equal observations. A caller owns the fingerprint and stability policy."""

    fingerprint: object = None
    since: float = 0.0
    last: float = 0.0
    frames: int = 0

    def reset(self):
        self.fingerprint = None
        self.frames = 0

    def observe(self, fingerprint, now, *, frames=2, seconds=0.0, max_gap=None) -> bool:
        interrupted = max_gap is not None and now - self.last > max_gap
        if not self.frames or interrupted or self.fingerprint != fingerprint:
            self.fingerprint = fingerprint
            self.since = now
            self.frames = 0
        self.last = now
        self.frames += 1
        return self.frames >= frames and now - self.since >= seconds


def safe_json_loads(text, default):
    if not text:
        return default
    try:
        return json.loads(text)
    except (TypeError, ValueError):
        return default


def param_dict(raw) -> dict | None:
    """Keep invalid input distinct from an intentionally empty configuration."""
    value = safe_json_loads(raw, None) if isinstance(raw, str) else raw
    return value if isinstance(value, dict) else None


def param_mode(raw):
    return (param_dict(raw) or {}).get("mode")
