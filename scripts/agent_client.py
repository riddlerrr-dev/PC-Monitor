"""A small test client for the hub's agent API, and the model for the real agent (#16).

    uv run python scripts/agent_client.py --hub https://<docker-machine>:8444 pair 123456
    uv run python scripts/agent_client.py --hub https://<docker-machine>:8444 checkin
    uv run python scripts/agent_client.py --hub https://<docker-machine>:8444 event power_on "PC turned on"
    uv run python scripts/agent_client.py --hub https://<docker-machine>:8444 ack 7 shown
    uv run python scripts/agent_client.py show

Use it only against the test hub (docs/testing.md), never the real one. It keeps its pin and token in a JSON file
(`--state`, default agent-client.json, which git ignores). The token is never printed.

What the real agent must do the same way (docs/decisions/0002-agent-api.md):

* Check the hub's key straight after the TLS handshake, before anything is sent on that connection, and close the
  connection if it's the wrong key. At pairing there is no pin yet: the key seen on that connection becomes the pin.
* Ignore the certificate's dates and name, and any certificate authority: the pin replaces them. TLS 1.2 or later.
* Give every call a time limit, connecting included.
"""

from __future__ import annotations

import argparse
import hashlib
import hmac
import http.client
import json
import os
import ssl
import sys
import uuid
from datetime import UTC, datetime
from pathlib import Path
from typing import Any
from urllib.parse import urlsplit

from cryptography import x509
from cryptography.hazmat.primitives import serialization

TIMEOUT = 10.0  # seconds, for connecting and for each read
VERSION = "0.0.1-test"


class PinMismatchError(Exception):
    """The hub answered with a key other than the one this client paired with."""


class HubError(Exception):
    def __init__(self, status: int, detail: Any) -> None:
        super().__init__(f"{status}: {detail}")
        self.status, self.detail = status, detail


def spki_sha256(cert_der: bytes) -> str:
    """The pin: SHA-256 of the certificate's SubjectPublicKeyInfo, as hex."""
    public_key = x509.load_der_x509_certificate(cert_der).public_key()
    der = public_key.public_bytes(serialization.Encoding.DER, serialization.PublicFormat.SubjectPublicKeyInfo)
    return hashlib.sha256(der).hexdigest()


def tls_context() -> ssl.SSLContext:
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    context.check_hostname = False  # the pin replaces the name and certificate authority checks
    context.verify_mode = ssl.CERT_NONE
    return context


class PinnedConnection(http.client.HTTPSConnection):
    """An HTTPS connection that checks the hub's key as soon as the handshake is done.

    http.client connects on the first send, so a request (with its code or token) is only written after
    connect() has returned, which it never does with the wrong key."""

    def __init__(self, host: str, port: int, pin: str | None, timeout: float = TIMEOUT) -> None:
        super().__init__(host, port, timeout=timeout, context=tls_context())
        self.pin = pin
        self.seen: str | None = None

    def connect(self) -> None:
        super().connect()  # TCP and the TLS handshake; nothing of ours has been sent
        assert isinstance(self.sock, ssl.SSLSocket)
        der = self.sock.getpeercert(binary_form=True)
        self.seen = spki_sha256(der) if der else None
        if self.seen is None or (self.pin is not None and not hmac.compare_digest(self.seen, self.pin)):
            self.close()
            raise PinMismatchError("The hub's key isn't the one this PC paired with. Nothing was sent.")


class AgentClient:
    def __init__(self, state_path: Path, hub: str | None = None, timeout: float = TIMEOUT) -> None:
        self.state_path, self.timeout = state_path, timeout
        self.state: dict[str, Any] = json.loads(state_path.read_text()) if state_path.exists() else {}
        if hub and self.state.get("hub") not in (None, hub):
            raise SystemExit(f"{state_path} belongs to {self.state['hub']}; use another --state for {hub}")
        self.hub = hub or self.state.get("hub")
        if not self.hub:
            raise SystemExit("Give --hub https://<host>:<agent port> the first time")
        url = urlsplit(self.hub)
        if url.scheme != "https" or not url.hostname:
            raise SystemExit("--hub must be https://<host>:<port>")
        self.host, self.port = url.hostname, url.port or 443

    def save(self) -> None:
        fd = os.open(self.state_path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
        with os.fdopen(fd, "w") as f:
            json.dump(self.state, f, indent=2)

    def call(self, path: str, body: dict[str, Any], *, auth: bool = True) -> tuple[Any, str | None]:
        """POST to the hub. Returns the reply and the key seen on the connection."""
        headers = {"Content-Type": "application/json"}
        if auth:
            if not self.state.get("token"):
                raise SystemExit("Not paired: run `pair <code>` first")
            headers["Authorization"] = f"Bearer {self.state['token']}"
        conn = PinnedConnection(self.host, self.port, self.state.get("pin"), self.timeout)
        try:
            conn.request("POST", path, json.dumps(body), headers)
            r = conn.getresponse()
            data = json.loads(r.read() or b"null")
        finally:
            conn.close()
        if r.status != 200:
            raise HubError(r.status, data.get("detail") if isinstance(data, dict) else data)
        return data, conn.seen

    def pair(self, code: str) -> int:
        data, seen = self.call("/agent/v1/pair", {"code": code}, auth=False)
        self.state.update(hub=self.hub, pin=seen, agent_id=data["agent_id"], token=data["token"])
        self.save()
        return int(data["agent_id"])

    def checkin(self, version: str = VERSION) -> dict[str, Any]:
        plan, _ = self.call("/agent/v1/checkin", {"version": version, "clock": datetime.now(UTC).isoformat()})
        assert isinstance(plan, dict)
        return plan

    def event(self, type_: str, message: str, at: datetime | None = None, id_: str | None = None) -> str:
        e = {
            "id": id_ or uuid.uuid4().hex,
            "type": type_,
            "time": (at or datetime.now(UTC)).isoformat(),
            "message": message,
        }
        data, _ = self.call("/agent/v1/events", {"events": [e]})
        return str(data["results"][0]["status"])

    def ack(self, command_id: int, result: str) -> None:
        self.call(f"/agent/v1/commands/{command_id}/ack", {"result": result})


def describe(plan: dict[str, Any]) -> str:
    lines = [f"Hub time {plan['hub_time']}, windows until {plan['horizon']}, {len(plan['windows'])} windows:"]
    lines += [f"  {w['start']} to {w['end']}" for w in plan["windows"][:5]]
    if len(plan["windows"]) > 5:
        lines.append("  …")
    b = plan["backup"]
    lines.append(
        f"Warnings {plan['warnings']}, countdown {plan['grace_seconds']}s, enforcing {plan['enforcement_enabled']}"
    )
    lines.append(f"Backup: {b['time_zone']}, holiday {b['holiday']['enabled']}, block {b['block']}")
    lines += [f"Command {c['id']}: {c['type']} {c['text']!r} (until {c['expires_at']})" for c in plan["commands"]]
    return "\n".join(lines)


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    p.add_argument("--hub", help="https://<host>:<agent port>, needed the first time")
    p.add_argument("--state", type=Path, default=Path("agent-client.json"))
    p.add_argument("--timeout", type=float, default=TIMEOUT)
    sub = p.add_subparsers(dest="command", required=True)
    sub.add_parser("pair").add_argument("code")
    sub.add_parser("checkin").add_argument("--version", default=VERSION)
    e = sub.add_parser("event")
    e.add_argument("type")
    e.add_argument("message")
    e.add_argument("--at", type=datetime.fromisoformat, help="when it happened (ISO 8601 with offset)")
    a = sub.add_parser("ack")
    a.add_argument("id", type=int)
    a.add_argument("result", choices=["shown", "not_shown"])
    sub.add_parser("show")
    args = p.parse_args(argv)

    client = AgentClient(args.state, args.hub, args.timeout)
    try:
        if args.command == "pair":
            print(f"Paired as PC {client.pair(args.code)}; the hub's key is {client.state['pin']}")
        elif args.command == "checkin":
            print(describe(client.checkin(args.version)))
        elif args.command == "event":
            print(client.event(args.type, args.message, args.at))
        elif args.command == "ack":
            client.ack(args.id, args.result)
            print("ok")
        else:
            s = client.state
            print(
                f"Hub {s.get('hub')}, PC {s.get('agent_id')}, pin {s.get('pin')}, "
                f"token {'saved' if s.get('token') else 'none'}"
            )
    except HubError as err:
        print(f"The hub said {err.status}: {err.detail}", file=sys.stderr)
        return 1
    except PinMismatchError as err:
        print(err, file=sys.stderr)
        return 2
    except (OSError, TimeoutError) as err:  # includes refused connections and timeouts
        print(f"Couldn't reach the hub: {err}", file=sys.stderr)
        return 3
    return 0


if __name__ == "__main__":
    sys.exit(main())
