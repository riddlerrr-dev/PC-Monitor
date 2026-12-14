"""The logo, home-screen icons and the INSTANCE_LABEL that marks a test hub."""

import json
import re
import struct
from contextlib import contextmanager
from pathlib import Path

import pytest
from fastapi.testclient import TestClient

from app import branding
from app.config import Config
from app.db import Database
from app.main import create_app

STATIC = Path(__file__).resolve().parent.parent / "app" / "static"
INDEX = (STATIC / "index.html").read_text(encoding="utf-8")
HOSTILE = "<script>\"'&"


@contextmanager
def hub(tmp_path, label=""):
    config = Config(data_dir=tmp_path, dry_run=True, secret_key="test", instance_label=label)
    with TestClient(create_app(config, db=Database(":memory:"), run_monitor=False)) as client:
        yield client


def links(page):
    """Every icon and manifest the page asks for."""
    return re.findall(r'(?:href|src)="([^"]*(?:icons/|\.webmanifest)[^"]*)"', page)


def test_without_a_label_the_page_is_unchanged(tmp_path):
    assert branding.page(INDEX, "") == INDEX
    with hub(tmp_path) as c:
        r = c.get("/")
        manifest = c.get("/manifest.webmanifest").json()
    assert r.headers["cache-control"] == "no-cache"
    assert "<title>PC Monitor</title>" in r.text
    assert 'test-banner"' not in r.text and "icons/test/" not in r.text
    assert manifest["name"] == manifest["short_name"] == "PC Monitor"
    assert [i["src"] for i in manifest["icons"]] == ["static/icons/icon-192.png", "static/icons/icon-512.png"]


def test_a_label_marks_the_page_and_manifest(tmp_path):
    with hub(tmp_path, "TEST") as c:
        page = c.get("/").text
        manifest = c.get("/manifest.webmanifest").json()
    assert "<title>TEST · PC Monitor</title>" in page
    assert 'apple-mobile-web-app-title" content="TEST Monitor"' in page
    assert "TEST hub, not the real one" in page
    assert links(page) == [
        "/static/icons/test/favicon.svg",
        "/static/icons/test/apple-touch-icon.png",
        "manifest.webmanifest",
        "/static/icons/test/favicon.svg",  # the header logo
    ]
    assert manifest["name"] == manifest["short_name"] == "TEST Monitor"
    assert [i["src"] for i in manifest["icons"]] == [
        "static/icons/test/icon-192.png",
        "static/icons/test/icon-512.png",
    ]


def test_the_banner_is_in_the_sticky_block_above_the_header():
    page = branding.page(INDEX, "TEST")
    assert page.index('<div class="top">') < page.index('class="test-banner"') < page.index('<header class="topbar"')
    assert page.index("</header>") < page.index('id="login-view"')  # so it shows when signing in too


def test_static_index_cannot_be_used_to_lose_the_banner(tmp_path):
    with hub(tmp_path, "TEST") as c:
        r = c.get("/static/index.html")
        first = c.get("/static/index.html", follow_redirects=False)
    assert "TEST hub, not the real one" in r.text
    assert first.status_code == 307  # not the file itself


def test_a_hostile_label_is_shown_as_text(tmp_path):
    with hub(tmp_path, HOSTILE) as c:
        page = c.get("/").text
        r = c.get("/manifest.webmanifest")
    assert '<script>"' not in page
    assert page.count("<script") == INDEX.count("<script")
    assert "&lt;script&gt;&quot;&#x27;&amp; hub, not the real one" in page
    assert 'content="&lt;script&gt;&quot;&#x27;&amp; Monitor"' in page
    assert json.loads(r.text)["name"] == f"{HOSTILE} Monitor"


@pytest.mark.parametrize(
    "broken",
    [
        INDEX.replace("<title>PC Monitor</title>", "<title>Monitor</title>"),
        INDEX.replace("<!-- test-banner -->", ""),
        INDEX.replace("</head>", "<title>PC Monitor</title></head>"),
    ],
)
def test_a_page_that_no_longer_matches_is_an_error(broken):
    with pytest.raises(ValueError, match="exactly once"):
        branding.page(broken, "TEST")


def test_a_broken_page_does_not_stop_the_server(tmp_path, monkeypatch):
    def fail(source, label):
        raise ValueError("broken")

    monkeypatch.setattr(branding, "page", fail)
    with hub(tmp_path, "TEST") as c:  # starting up doesn't build the page
        assert c.get("/api/health").status_code == 200


def test_manifest_type_and_start_url(tmp_path):
    with hub(tmp_path) as c:
        r = c.get("/manifest.webmanifest")
    assert r.headers["content-type"] == "application/manifest+json"
    assert r.json()["start_url"] == "./" and r.json()["display"] == "standalone"


@pytest.mark.parametrize("label", ["", "TEST"])
def test_everything_linked_is_served(tmp_path, label):
    with hub(tmp_path, label) as c:
        refs = links(c.get("/").text) + [i["src"] for i in c.get("/manifest.webmanifest").json()["icons"]]
        for ref in refs:
            assert c.get("/" + ref.lstrip("/")).status_code == 200, ref


@pytest.mark.parametrize(
    ("value", "label"),
    [("TEST", "TEST"), ("  STAGING  ", "STAGING"), ("   ", ""), ("x" * 30, "x" * 20), ("a" * 19 + " b", "a" * 19)],
)
def test_label_from_the_environment(tmp_path, value, label):
    assert Config.from_env({"DATA_DIR": str(tmp_path), "INSTANCE_LABEL": value}).instance_label == label


@pytest.mark.parametrize("folder", ["icons", "icons/test"])
@pytest.mark.parametrize(
    ("name", "size"), [("apple-touch-icon.png", 180), ("icon-192.png", 192), ("icon-512.png", 512)]
)
def test_committed_pngs_are_the_right_size(folder, name, size):
    data = (STATIC / folder / name).read_bytes()
    assert data[:8] == b"\x89PNG\r\n\x1a\n"
    assert struct.unpack(">II", data[16:24]) == (size, size)
