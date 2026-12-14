"""Build the GitHub Pages demo: the real front end, plus a pretend server that runs in the browser.

    python scripts/build_demo.py            # writes _site/
    python -m http.server -d _site 8000     # then open http://localhost:8000

The demo is the real app/static front end, unchanged, with demo/demo-api.js loaded before app.js.
That script answers the page's /api/ requests itself with made-up data, so no server is needed.
Uses only the standard library, so CI can run it without installing anything.
"""

from __future__ import annotations

import shutil
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
STATIC = ROOT / "app" / "static"
DEMO = ROOT / "demo"


def build(out: Path) -> Path:
    if out.exists():
        shutil.rmtree(out)
    shutil.copytree(STATIC, out / "static", ignore=shutil.ignore_patterns("index.html", "manifest.webmanifest"))
    shutil.copy2(STATIC / "manifest.webmanifest", out / "manifest.webmanifest")  # next to index.html, as on the hub
    shutil.copy2(DEMO / "demo-api.js", out / "static" / "demo-api.js")

    html = (STATIC / "index.html").read_text(encoding="utf-8")
    # Pages serves the site from /<repo>/, not from the domain root, so paths must be relative
    if html.count('"/static/') < 5:
        raise SystemExit("index.html no longer links /static/ files the way this script expects")
    html = html.replace('"/static/', '"static/')
    app_tag = '<script src="static/app.js"></script>'
    if app_tag not in html:
        raise SystemExit("couldn't find app.js in index.html")
    html = html.replace(app_tag, '<script src="static/demo-api.js"></script>\n' + app_tag)
    html = html.replace("<title>PC Monitor</title>", "<title>PC Monitor (demo)</title>")
    (out / "index.html").write_text(html, encoding="utf-8")
    return out


if __name__ == "__main__":
    target = build(Path(sys.argv[1]) if len(sys.argv) > 1 else ROOT / "_site")
    print(f"Demo site written to {target}")
