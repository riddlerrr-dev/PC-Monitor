"""Make the PNG icons from the SVG logos in app/static/icons. Run it after changing a logo, and commit the results.

    uv run --with playwright playwright install chromium    # the first time only: downloads the browser
    uv run --with playwright python scripts/make_icons.py

Playwright is only borrowed for the run: it isn't a dependency of the app and isn't in the Docker image.
"""

from __future__ import annotations

from pathlib import Path

from playwright.sync_api import sync_playwright

ICONS = Path(__file__).resolve().parent.parent / "app" / "static" / "icons"
# file name -> (size in pixels, rounded corners). iOS rounds the home-screen icon itself and paints any
# transparency black, so that one is square.
SIZES = {"apple-touch-icon.png": (180, False), "icon-192.png": (192, True), "icon-512.png": (512, True)}


def main() -> None:
    with sync_playwright() as p:
        browser = p.chromium.launch()
        page = browser.new_page()
        for folder in (ICONS, ICONS / "test"):
            logo = (folder / "logo.svg").read_text(encoding="utf-8")
            for name, (size, rounded) in SIZES.items():
                svg = logo if rounded else logo.replace('rx="22"', 'rx="0"')
                svg = svg.replace("<svg ", f'<svg width="{size}" height="{size}" style="display:block" ', 1)
                page.set_viewport_size({"width": size, "height": size})
                page.set_content(f'<!DOCTYPE html><meta charset="utf-8"><body style="margin:0">{svg}')
                page.screenshot(path=folder / name, omit_background=True)
                print(f"{(folder / name).relative_to(ICONS)}: {size}x{size}")
        browser.close()


if __name__ == "__main__":
    main()
