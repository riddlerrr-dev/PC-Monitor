"""Counting failed attempts per address, for logins and pairing codes."""

from __future__ import annotations

import time
from collections import defaultdict


class LoginLimiter:
    """At most `limit` failed logins per address in `window` seconds."""

    def __init__(self, limit: int = 8, window: int = 600) -> None:
        self.limit, self.window = limit, window
        self._failures: dict[str, list[float]] = defaultdict(list)

    def blocked(self, key: str) -> bool:
        recent = [t for t in self._failures[key] if t > time.time() - self.window]
        self._failures[key] = recent
        return len(recent) >= self.limit

    def failed(self, key: str) -> None:
        self._failures[key].append(time.time())

    def succeeded(self, key: str) -> None:
        self._failures.pop(key, None)
