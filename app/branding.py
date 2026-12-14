"""Marking a hub that isn't the real one, such as the test hub (the INSTANCE_LABEL setting).

The server puts the label into the page and the web app manifest before sending them, so they're right
before sign-in and when a phone saves a home-screen bookmark. With no label, both are sent unchanged.
"""

from __future__ import annotations

import html
from typing import Any


def _replacements(label: str) -> dict[str, str]:
    """What changes in index.html: each key must appear in it exactly once."""
    text = html.escape(label, quote=True)
    return {
        "<title>PC Monitor</title>": f"<title>{text} · PC Monitor</title>",
        '<meta name="apple-mobile-web-app-title" content="PC Monitor">': (
            f'<meta name="apple-mobile-web-app-title" content="{text} Monitor">'
        ),
        'href="/static/icons/favicon.svg"': 'href="/static/icons/test/favicon.svg"',
        'href="/static/icons/apple-touch-icon.png"': 'href="/static/icons/test/apple-touch-icon.png"',
        'src="/static/icons/favicon.svg"': 'src="/static/icons/test/favicon.svg"',  # the header logo
        "<!-- test-banner -->": f'<div class="test-banner" role="note"><p>{text} hub, not the real one</p></div>',
    }


def page(source: str, label: str) -> str:
    """index.html with the label shown. Raises ValueError if index.html no longer matches, rather than
    sending a page that looks like the real hub's."""
    if not label:
        return source
    changes = _replacements(label)
    for old in changes:  # all checked before any change, so the label itself can't affect the count
        if (found := source.count(old)) != 1:
            raise ValueError(f"index.html should contain {old!r} exactly once, not {found} times")
    for old, new in changes.items():
        source = source.replace(old, new)
    return source


def manifest(data: dict[str, Any], label: str) -> dict[str, Any]:
    """The web app manifest, with the home-screen name and icons for this label."""
    if not label:
        return data
    name = f"{label} Monitor"
    icons = [icon | {"src": icon["src"].replace("static/icons/", "static/icons/test/")} for icon in data["icons"]]
    return data | {"name": name, "short_name": name, "icons": icons}
