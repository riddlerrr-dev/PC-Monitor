"""The hub's key for the agent port: made once, never replaced, and its certificate renewed from it."""

from __future__ import annotations

import os
import stat
from datetime import UTC, datetime, timedelta
from pathlib import Path

import pytest
from cryptography import x509
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec
from fastapi.testclient import TestClient

from app import hubkey
from app.config import Config
from app.db import Database
from app.main import create_app
from tests.conftest import H

POSIX = os.name == "posix"
NOW = datetime(2026, 12, 15, 17, 0, tzinfo=UTC)


def cert_pin(folder: Path) -> str:
    cert = x509.load_pem_x509_certificate((folder / hubkey.CERT_FILE).read_bytes())
    return hubkey.cert_fingerprint(cert.public_bytes(serialization.Encoding.DER))


def test_first_start_makes_a_p256_key_and_a_matching_certificate(tmp_path: Path) -> None:
    k = hubkey.load_or_create(tmp_path / "tls", NOW)
    assert k.ready and k.problem is None
    key = serialization.load_pem_private_key(k.key_path.read_bytes(), password=None)
    assert isinstance(key, ec.EllipticCurvePrivateKey) and isinstance(key.curve, ec.SECP256R1)
    assert cert_pin(tmp_path / "tls") == k.fingerprint == hubkey.spki_sha256(key.public_key())
    assert len(k.display.split()) == 16 and k.display.upper() == k.display
    assert not list((tmp_path / "tls").glob(hubkey.TEMP_GLOB))  # no temporary file left


@pytest.mark.skipif(not POSIX, reason="file modes are POSIX")
def test_the_key_is_readable_only_by_the_app(tmp_path: Path) -> None:
    k = hubkey.load_or_create(tmp_path / "tls", NOW)
    assert stat.S_IMODE(k.key_path.stat().st_mode) == 0o600
    assert stat.S_IMODE((tmp_path / "tls").stat().st_mode) == 0o700


def test_the_key_survives_a_restart(tmp_path: Path) -> None:
    first = hubkey.load_or_create(tmp_path, NOW)
    pem = first.key_path.read_bytes()
    again = hubkey.load_or_create(tmp_path, NOW + timedelta(days=30))
    assert again.fingerprint == first.fingerprint and first.key_path.read_bytes() == pem


def test_the_key_survives_a_rebuild(tmp_path: Path) -> None:
    """A rebuilt image starts with nothing but the data folder: the app must find the same key there."""

    def fingerprint() -> str | None:
        config = Config(data_dir=tmp_path, dry_run=True, secret_key="test")
        app = create_app(config, db=Database(tmp_path / "pcmonitor.db"), run_monitor=False)
        return app.state.services.agents.key.fingerprint

    first = fingerprint()
    assert first and fingerprint() == first


def test_a_lost_or_wrong_certificate_is_renewed_with_the_same_key(tmp_path: Path) -> None:
    k = hubkey.load_or_create(tmp_path, NOW)
    k.cert_path.unlink()
    assert hubkey.load_or_create(tmp_path, NOW).fingerprint == k.fingerprint == cert_pin(tmp_path)
    # A certificate for another key (say, restored from the wrong backup) is replaced, the key kept
    other = ec.generate_private_key(ec.SECP256R1())
    k.cert_path.write_bytes(hubkey.make_cert(other, NOW))
    assert hubkey.load_or_create(tmp_path, NOW).fingerprint == k.fingerprint == cert_pin(tmp_path)
    k.cert_path.write_bytes(b"not a certificate")
    assert hubkey.load_or_create(tmp_path, NOW).fingerprint == cert_pin(tmp_path)


def test_a_certificate_near_its_end_is_renewed(tmp_path: Path) -> None:
    k = hubkey.load_or_create(tmp_path, NOW)
    before = k.cert_path.read_bytes()
    hubkey.load_or_create(tmp_path, NOW + timedelta(days=hubkey.CERT_DAYS - 400))  # over a year left: kept
    assert k.cert_path.read_bytes() == before
    later = NOW + timedelta(days=hubkey.CERT_DAYS - 300)  # under a year left
    again = hubkey.load_or_create(tmp_path, later)
    assert k.cert_path.read_bytes() != before and again.fingerprint == k.fingerprint
    cert = x509.load_pem_x509_certificate(k.cert_path.read_bytes())
    assert cert.not_valid_after_utc > later + timedelta(days=3000)


@pytest.mark.parametrize(
    "contents", [b"", b"garbage", b"-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----\n"]
)
def test_an_unreadable_key_is_never_replaced(tmp_path: Path, contents: bytes) -> None:
    key = tmp_path / hubkey.KEY_FILE
    key.write_bytes(contents)
    k = hubkey.load_or_create(tmp_path, NOW)
    assert not k.ready and k.fingerprint is None
    assert k.problem and "Restore it from a backup" in k.problem
    assert key.read_bytes() == contents  # left exactly as it was
    assert not (tmp_path / hubkey.CERT_FILE).exists()


def test_a_key_of_the_wrong_kind_is_not_used(tmp_path: Path) -> None:
    weak = ec.generate_private_key(ec.SECP384R1())  # not one the agent's TLS is promised to handle
    pem = weak.private_bytes(
        serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()
    )
    (tmp_path / hubkey.KEY_FILE).write_bytes(pem)
    k = hubkey.load_or_create(tmp_path, NOW)
    assert not k.ready and (tmp_path / hubkey.KEY_FILE).read_bytes() == pem


@pytest.mark.skipif(not POSIX or os.geteuid() == 0, reason="needs POSIX permissions, and root can read anything")
def test_a_key_without_read_permission_is_never_replaced(tmp_path: Path) -> None:
    k = hubkey.load_or_create(tmp_path, NOW)
    pem = k.key_path.read_bytes()
    k.key_path.chmod(0)
    try:
        again = hubkey.load_or_create(tmp_path, NOW)
        assert not again.ready and again.problem
    finally:
        k.key_path.chmod(0o600)
    assert k.key_path.read_bytes() == pem


def test_a_crash_while_writing_leaves_no_key_and_the_next_start_recovers(tmp_path: Path) -> None:
    (tmp_path / ".hub-0123456789abcdef.tmp").write_bytes(b"-----BEGIN PRIV")  # half-written before a crash
    (tmp_path / ".hub-fedcba9876543210.tmp").write_bytes(b"")
    k = hubkey.load_or_create(tmp_path, NOW)
    assert k.ready
    assert not list(tmp_path.glob(hubkey.TEMP_GLOB))


def test_creating_a_key_never_overwrites_one(tmp_path: Path) -> None:
    """The link fails if the file exists (say, another start got there first): that key is kept."""
    k = hubkey.load_or_create(tmp_path, NOW)
    pem = k.key_path.read_bytes()
    hubkey.create_key(k.key_path)
    assert k.key_path.read_bytes() == pem
    assert not list(tmp_path.glob(hubkey.TEMP_GLOB))


def test_admins_see_a_key_problem_and_others_dont(tmp_path: Path) -> None:
    tls = tmp_path / "agent-tls"
    tls.mkdir()
    (tls / hubkey.KEY_FILE).write_bytes(b"garbage")
    config = Config(data_dir=tmp_path, dry_run=True, secret_key="test")
    app = create_app(config, db=Database(":memory:"), run_monitor=False)
    with TestClient(app) as web:
        web.post("/api/setup", json={"username": "alex", "password": "password123"}, headers=H)
        assert any("can't be read" in p for p in web.get("/api/status").json()["problems"])
        overview = web.get("/api/agents").json()
        assert overview["fingerprint"] is None and overview["problems"]
        web.post("/api/users", json={"username": "mum", "password": "password1"}, headers=H)
        web.post("/api/logout", headers=H)
        web.post("/api/login", json={"username": "mum", "password": "password1"}, headers=H)
        assert not any("key" in p for p in web.get("/api/status").json()["problems"])
    assert (tls / hubkey.KEY_FILE).read_bytes() == b"garbage"
