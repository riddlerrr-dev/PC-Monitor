"""The GitHub Pages demo stays in step with the real app."""

import json
import re
from pathlib import Path

from app.db import EVENT_CATEGORIES, EVENT_TYPES
from scripts.build_demo import build

ROOT = Path(__file__).resolve().parent.parent
DEMO_JS = (ROOT / "demo" / "demo-api.js").read_text(encoding="utf-8")


def demo_constant(name: str) -> dict[str, str]:
    m = re.search(rf"/\*{name}\*/(\{{.*?\}})/\*END\*/", DEMO_JS, re.S)
    assert m, f"{name} block not found in demo/demo-api.js"
    data: dict[str, str] = json.loads(m.group(1))
    return data


def test_demo_event_labels_match_the_server():
    assert demo_constant("EVENT_TYPES") == EVENT_TYPES


def test_demo_event_categories_match_the_server():
    assert demo_constant("EVENT_CATEGORIES") == EVENT_CATEGORIES


def test_build_makes_a_self_contained_site(tmp_path):
    out = build(tmp_path / "site")
    html = (out / "index.html").read_text(encoding="utf-8")
    assert '"/static/' not in html  # relative paths: Pages serves from /<repo>/
    assert html.index("demo-api.js") < html.index("static/app.js")  # pretend server first
    for ref in re.findall(r'(?:src|href)="(static/[^"]+)"', html):
        assert (out / ref).is_file(), f"{ref} is linked but missing"
    assert not (out / "static" / "index.html").exists()
    assert "<title>PC Monitor (demo)</title>" in html
    assert 'class="test-banner"' not in html
    manifest = json.loads((out / "manifest.webmanifest").read_text(encoding="utf-8"))
    assert manifest["name"] == "PC Monitor" and manifest["start_url"] == "./"
    for icon in manifest["icons"]:
        assert (out / icon["src"]).is_file(), f"{icon['src']} is in the manifest but missing"
