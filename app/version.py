"""Which commit the server was built from, and noticing when that changes.

The Dockerfile writes version.json next to the app folder while building the image. There is none when
running from source, or when the image was built without the Git history (a ZIP download).
"""

from __future__ import annotations

import json
import logging
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Any

from .db import Database

log = logging.getLogger("pcmonitor.version")

VERSION_FILE = Path(__file__).resolve().parent.parent / "version.json"
SAVED_KEY = "server_version"  # the version that ran last time, one of db.INTERNAL_KEYS


@dataclass(frozen=True)
class Version:
    commit: str
    date: str  # when that commit was made (ISO 8601)
    modified: bool = False  # built with changes that weren't committed

    @property
    def label(self) -> str:
        return self.commit[:7] + (" (modified)" if self.modified else "")


def _parse(data: Any) -> Version:
    """Extra fields are ignored, so a version saved by a later release can still be read."""
    return Version(str(data["commit"]), str(data["date"]), bool(data["modified"]))


def load(path: Path = VERSION_FILE) -> Version | None:
    """The version of this build, or None if it isn't known."""
    try:
        return _parse(json.loads(path.read_text(encoding="utf-8")))
    except (OSError, ValueError, KeyError, TypeError):
        return None


def _saved(db: Database) -> Version | None:
    """The version that ran last time, or None if there isn't one that can be read."""
    try:
        data = db.get_internal(SAVED_KEY)
        return None if data is None else _parse(data)
    except (ValueError, KeyError, TypeError):
        return None


def record(db: Database, version: Version | None, ts: int) -> None:
    """Call at start-up: logs "Server updated" if a different version ran last time, then saves this one.
    An unknown version changes nothing, so the next known one is still compared with the last."""
    if version is None:
        return
    before = _saved(db)
    if before and (before.commit, before.modified) != (version.commit, version.modified):
        message = f"Updated from {before.label} to {version.label}"
        db.add_event("server_updated", message, ts=ts)
        log.info("event server_updated: %s", message)
    db.set_setting(SAVED_KEY, asdict(version))
