"""The hub's key pair and certificate for the agent's HTTPS port (docs/decisions/0002-agent-api.md).

Agents pin the SHA-256 of the key's SubjectPublicKeyInfo, so the key is the hub's identity: losing or replacing it
means pairing every PC again. Hence the rules here:

* The key is made once, written to a temporary file, flushed to disk and hard-linked into place. `os.link` fails if
  a key already exists, so an existing key is never overwritten, and a crash can never leave an empty or half-written
  key behind (only a temporary file, removed at the next start).
* A key that exists but can't be read is never replaced. The agent port stays off and admins are told to restore it.
* The certificate is only a wrapper for the key. It is remade from the same key whenever it is missing, unreadable,
  for another key, or close to its end date. Agents ignore its dates and name.

Nothing here logs or returns key material.
"""

from __future__ import annotations

import contextlib
import hashlib
import logging
import os
import secrets
from dataclasses import dataclass
from datetime import UTC, datetime, timedelta
from pathlib import Path

from cryptography import x509
from cryptography.exceptions import UnsupportedAlgorithm
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec, rsa
from cryptography.x509.oid import ExtendedKeyUsageOID, NameOID

log = logging.getLogger("pcmonitor.hubkey")

KEY_FILE = "hub-key.pem"
CERT_FILE = "hub-cert.pem"
TEMP_GLOB = ".hub-*.tmp"
CERT_DAYS = 3650
RENEW_WITHIN = timedelta(days=365)
CERT_NAME = "PC Monitor hub"

PrivateKey = ec.EllipticCurvePrivateKey | rsa.RSAPrivateKey


def key_unreadable(path: Path) -> str:
    return (
        f"The hub's agent key ({path}) can't be read, so PCs can't connect to this hub. It hasn't been replaced, "
        "because a new key would mean pairing every PC again. Restore it from a backup of the data folder, or fix "
        "its permissions, then restart."
    )


@dataclass(frozen=True)
class HubKey:
    key_path: Path
    cert_path: Path
    fingerprint: str | None  # SHA-256 of the SubjectPublicKeyInfo, lower-case hex; None if there's no usable key
    problem: str | None = None

    @property
    def ready(self) -> bool:
        return self.fingerprint is not None and self.problem is None

    @property
    def display(self) -> str:
        """The fingerprint for people: upper-case hex in groups of four."""
        f = (self.fingerprint or "").upper()
        return " ".join(f[i : i + 4] for i in range(0, len(f), 4))


def spki_sha256(public_key: ec.EllipticCurvePublicKey | rsa.RSAPublicKey) -> str:
    der = public_key.public_bytes(serialization.Encoding.DER, serialization.PublicFormat.SubjectPublicKeyInfo)
    return hashlib.sha256(der).hexdigest()


def cert_fingerprint(cert_der: bytes) -> str:
    """The pin for a certificate as an agent sees it on the wire."""
    public_key = x509.load_der_x509_certificate(cert_der).public_key()
    if not isinstance(public_key, ec.EllipticCurvePublicKey | rsa.RSAPublicKey):
        raise ValueError("unsupported key type")
    return spki_sha256(public_key)


def _fsync_dir(folder: Path) -> None:
    with contextlib.suppress(OSError):  # not possible on Windows, which doesn't need it
        fd = os.open(folder, os.O_RDONLY)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)


def _write_new(path: Path, data: bytes, mode: int) -> Path:
    """Write `data` to a new temporary file next to `path` and flush it to disk. Returns the temporary path."""
    tmp = path.with_name(f".hub-{secrets.token_hex(8)}.tmp")
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0), mode)
    try:
        with os.fdopen(fd, "wb") as f:
            f.write(data)
            f.flush()
            os.fsync(f.fileno())
    except BaseException:
        tmp.unlink(missing_ok=True)
        raise
    return tmp


def create_key(path: Path) -> None:
    """Make a key at `path` unless one is already there. Never overwrites, never leaves a partial file."""
    key = ec.generate_private_key(ec.SECP256R1())
    pem = key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption())
    tmp = _write_new(path, pem, 0o600)
    try:
        os.link(tmp, path)  # fails with FileExistsError if a key appeared meanwhile: that one is kept
    except FileExistsError:
        log.warning("a hub key already exists at %s; keeping it", path)
    finally:
        tmp.unlink(missing_ok=True)
    _fsync_dir(path.parent)


def _load_key(path: Path) -> PrivateKey:
    key = serialization.load_pem_private_key(path.read_bytes(), password=None)
    if isinstance(key, ec.EllipticCurvePrivateKey) and isinstance(key.curve, ec.SECP256R1):
        return key
    if isinstance(key, rsa.RSAPrivateKey) and key.key_size >= 2048:
        return key
    raise ValueError("not an ECDSA P-256 or RSA 2048+ key")


def _cert_ok(path: Path, key: PrivateKey, now: datetime) -> bool:
    try:
        cert = x509.load_pem_x509_certificate(path.read_bytes())
        public_key = cert.public_key()
    except (OSError, ValueError, UnsupportedAlgorithm):
        return False
    if not isinstance(public_key, ec.EllipticCurvePublicKey | rsa.RSAPublicKey):
        return False
    same_key = spki_sha256(public_key) == spki_sha256(key.public_key())
    return same_key and cert.not_valid_after_utc - now > RENEW_WITHIN


def make_cert(key: PrivateKey, now: datetime) -> bytes:
    name = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, CERT_NAME)])
    cert = (
        x509.CertificateBuilder()
        .subject_name(name)
        .issuer_name(name)
        .public_key(key.public_key())
        .serial_number(x509.random_serial_number())
        .not_valid_before(now - timedelta(days=1))
        .not_valid_after(now + timedelta(days=CERT_DAYS))
        .add_extension(x509.BasicConstraints(ca=False, path_length=None), critical=True)
        .add_extension(x509.ExtendedKeyUsage([ExtendedKeyUsageOID.SERVER_AUTH]), critical=False)
        .sign(key, hashes.SHA256())
    )
    return cert.public_bytes(serialization.Encoding.PEM)


def load_or_create(folder: Path, now: datetime | None = None) -> HubKey:
    """The hub's key and certificate in `folder`, making them if this is the first start."""
    now = now or datetime.now(UTC)
    key_path, cert_path = folder / KEY_FILE, folder / CERT_FILE
    try:
        folder.mkdir(mode=0o700, parents=True, exist_ok=True)
        with contextlib.suppress(OSError):
            folder.chmod(0o700)
        for leftover in folder.glob(TEMP_GLOB):  # from a start that crashed while writing
            leftover.unlink(missing_ok=True)
        if not os.path.lexists(key_path):  # a broken link counts as a key that exists but can't be read
            create_key(key_path)
            log.info("created the hub's agent key in %s", folder)
    except OSError as e:
        log.error("couldn't create the hub's agent key in %s: %s", folder, e.strerror or type(e).__name__)
        problem = f"The hub couldn't save its agent key in {folder}, so PCs can't connect to this hub."
        return HubKey(key_path, cert_path, None, problem)

    try:
        key = _load_key(key_path)
    except (OSError, ValueError, TypeError, UnsupportedAlgorithm) as e:
        # Only the kind of error: never anything read from the file
        log.error("the hub's agent key can't be read (%s); the agent port stays off", type(e).__name__)
        return HubKey(key_path, cert_path, None, key_unreadable(key_path))

    fingerprint = spki_sha256(key.public_key())
    if not _cert_ok(cert_path, key, now):
        try:
            tmp = _write_new(cert_path, make_cert(key, now), 0o644)
            os.replace(tmp, cert_path)
            _fsync_dir(folder)
            log.info("made a new certificate for the hub's agent key")
        except OSError as e:
            log.error("couldn't write the hub's certificate: %s", e.strerror or type(e).__name__)
            problem = f"The hub couldn't write its agent certificate in {folder}, so PCs can't connect to this hub."
            return HubKey(key_path, cert_path, fingerprint, problem)
    return HubKey(key_path, cert_path, fingerprint)
