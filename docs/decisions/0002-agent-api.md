# 0002: The agent API, pairing and trust

- **Status:** accepted 2026-12-15 (approved with the plan for #15).
- **Issue:** #15. **Builds on:** 0001 ("TLS pinning" and "Enforcement model"). **Used by:** #16, #17, #18, #19.

## Context

The Windows agent (0001) needs to join one hub and then talk only to it, over the home network. There is no cloud and
no certificate authority: the hub is a Docker container in someone's house. The hub must accept only the PCs it
paired, and a paired agent must refuse any other hub.

## Options

| Question | Options | Chosen |
|---|---|---|
| Transport | Reuse the web port; HTTPS on the web port; a separate HTTPS port | **A separate HTTPS port.** The dashboard stays as it is, and a credential can never travel over plain HTTP |
| Hub identity | A CA-signed certificate; pin the whole certificate; pin the public key | **Pin the public key** (SHA-256 of SubjectPublicKeyInfo): works self-signed, and survives renewing the certificate |
| First contact | Type the fingerprint into the installer; trust the first hub reached | **Trust the first hub reached** (decided with the owner): a parent types a short code, which is easy from a phone |
| Credential | Client certificates; a random bearer token | **A random bearer token**, stored hashed |
| Rules on the agent | Send the rules; send precomputed windows | **Precomputed windows** (0001), plus the small weekly backup |

## Decision

### Transport

- HTTPS on its own port, `AGENT_PORT` (default **8443**; the test hub uses **8444**, as both hubs share the
  Docker machine's network). It runs in the same process as the web app, so there is still one monitor loop.
- TLS 1.2 is the minimum, set explicitly on the server's `SSLContext`.
- The agent port serves only `/agent/v1/…`. The web port answers `/agent/…` with 404 and a hint, so a credential
  is never sent over plain HTTP.
- HTTPS for the dashboard is out of scope.

### The hub's key and pinning

- On first start the hub creates an **ECDSA P-256** key (supported by Windows' own TLS, SChannel) and a self-signed
  certificate in `<data>/agent-tls/`:
  - `hub-key.pem` is readable only by the app (mode 0600; the folder is 0700).
  - The key is written to a temporary file, flushed to disk, then hard-linked into place with `os.link`, which
    fails if a key already exists. So the hub can never overwrite a key, and a crash can't leave an empty one.
- **It never replaces an existing key.** If the key file exists but can't be read or parsed, the agent port stays
  off and admins see a problem telling them to restore it from a backup. A new key would cut off every paired PC.
- The certificate is renewed from the same key at start-up if it is missing, unreadable, for a different key, or has
  less than a year left. It is valid for 10 years, with the name "PC Monitor hub". Agents ignore its dates and name.
- **The pin** is the SHA-256 of the certificate's SubjectPublicKeyInfo (DER). The agent reads it from the TLS
  connection when it pairs, and from then on accepts only that key. The hub never sends its own fingerprint in the
  API. Settings shows it to admins (uppercase hex in groups of four) so a later installer option could check it.

### Pairing

- An admin makes a **6-digit code** in the dashboard (from `secrets`). Only one code exists at a time, and making a
  new one cancels the old one. A code works once, lasts 10 minutes, and is kept only in memory, so a restart
  cancels it.
- **Wrong codes:** after 5 wrong codes in total, from any address, the code is cancelled and a System event
  "Pairing code cancelled" is logged. Each address is also limited to 10 failed tries an hour (429). A guesser gets
  at most 5 tries in a million per code.
- **One paired PC per hub for now.** While a PC that has checked in at least once is paired, making a code or
  pairing is refused (409) until it is unpaired. A pairing that has never checked in doesn't count, because its
  reply may have been lost: a new pairing replaces it and deletes its token.
- The agent checks the pin straight after the TLS handshake, before it sends a code or token on that connection,
  and gives every call a time limit.
- `POST /agent/v1/pair {"code": "123456"}` returns `{"agent_id": 1, "token": "…"}`. The token is
  `secrets.token_urlsafe(32)` (32 random bytes), stored only as its SHA-256 hash (a slow hash isn't needed for a long
  random secret) and compared with `hmac.compare_digest`. "PC paired" is logged as a System event.

### Authentication

- Every other agent route needs `Authorization: Bearer <token>`. An unknown or revoked token gets 401 with
  `WWW-Authenticate: Bearer`.
- The agent app has no session middleware, so cookies mean nothing there. Web routes use only the session cookie
  and ignore the header.
- Agent routes don't need the browser CSRF header, because they don't use cookies.

### Unpairing

An admin presses **Unpair**. The token's hash is deleted at once, and the row is kept with `unpaired_at` so old
events still say which PC they came from. "PC unpaired" is logged, and the token gets 401 from then on. What the
agent does then is #16's job: it must keep enforcing from its saved list.

### Endpoints

All on the agent port, in JSON. All times are ISO 8601 in UTC with `Z`. Request bodies over 64 KiB get 413, with or
without a `Content-Length` (chunked bodies are counted as they arrive). Validation errors never echo the input back.

| Method and path | Body | Reply |
|---|---|---|
| `POST /agent/v1/pair` | `{code}` | `{agent_id, token}` |
| `POST /agent/v1/checkin` | `{version, clock}` | the plan (below) |
| `POST /agent/v1/events` | `{events: [{id, type, time, message}]}`, at most 100 | `{results: [{id, status}]}`, where `status` is `stored`, `duplicate` or `rejected` |
| `POST /agent/v1/commands/{id}/ack` | `{result: "shown" \| "not_shown"}` | `{ok: true}` |

**Check-in** is the heartbeat, and its reply is the plan, so the agent makes one call each time it checks in. The hub
records the time, the agent's `version` (1–32 characters from `0-9 A-Z a-z . + -`, otherwise 422) and the agent's
`clock` reading on the PC's row, and nothing else. It keeps only the latest check-in, not a history.

**The plan** is built from a fixed list of fields and never by copying the settings, so it never holds the ntfy
address or token, or user names (`by` fields):

```json
{
  "hub_time": "2026-12-15T16:00:00Z",
  "horizon": "2027-01-12T16:00:00Z",
  "windows": [{"start": "2026-12-15T16:00:00Z", "end": "2026-12-15T21:00:00Z"}],
  "warnings": [15, 5, 1],
  "grace_seconds": 60,
  "enforcement_enabled": true,
  "backup": {
    "time_zone": "Europe/London",
    "schedule": {"mon": {"mode": "window", "start": "16:00", "end": "21:00"}},
    "holiday": {"enabled": false, "mode": "window", "start": "09:00", "end": "23:00", "until": null},
    "block": {"active": false, "until": null}
  },
  "commands": [{"id": 7, "type": "message", "text": "Dinner in 10 minutes", "expires_at": "2026-12-15T16:30:00Z"}]
}
```

(`schedule` has all seven days; one is shown.)

- `windows`: the allowed time for the next 28 days, from `policy.allowed_windows()`, with Block taken out and extra
  time added. A window already under way keeps its real start. Windows are in order and don't overlap.
  - A dated Block removes the time up to its end.
  - An open-ended Block removes everything.
- `horizon`: where the list ends. A window that ends exactly at `horizon` was cut there. The agent must read it as
  "carries on into the weekly backup", not as a deadline (for example holiday mode "all day" with no end date).
- `hub_time`: a trusted time, for #17's clock check.
- `warnings`, `grace_seconds`, `enforcement_enabled`: as in 0001.
- `backup`: the weekly backup from 0001.
  - The schedule's rules are `HH:MM` local times in `time_zone` (an IANA name).
  - `holiday.until` is a local date, inclusive.
  - `block` is the current Block: `until` is a UTC instant, or null for "until unblocked".

**Commands** (only `message` for now) have an id and an expiry time. They are sent at every check-in until they are
acknowledged or expire.

- An ack for a command that belongs to another PC, or doesn't exist, gets 404.
- `shown` logs `message_sent` once, with who sent it, as today. `not_shown` (nobody signed in) logs nothing.
  Acknowledging twice is harmless.
- Nothing in the dashboard queues them yet (#18).

**Events** have an id made by the agent (1–64 characters from `A-Z a-z 0-9 _ -`). A batch sent twice, for example
after a lost reply, is stored once, because ids are unique per PC.

- The hub accepts only a fixed list of types an agent may report: `power_on`, `power_on_outside`, `warning`,
  `shutdown_sent` and `shutdown_failed`. Later issues add their own. Anything else, such as Changes events or the
  hub's own System events, is answered `rejected` and not stored, so the agent can drop it rather than retry for
  ever. `message` is at most 200 characters.
- The hub stores both the agent's time and the time it received the event. If the event arrives more than 5 minutes
  late, it is stored at the agent's time and marked **reported late**.
- If the agent's time is more than 5 minutes in the future, or before the PC was paired, the event is stored at the
  received time and flagged `doubtful` (shown as "PC clock looked wrong"), with the claimed time kept.
- Agent events don't send phone notifications yet (#18).

### Storage

- New table `agents`: id, token hash, paired and unpaired times, version, last check-in, and the agent's clock at
  that check-in.
- New table `agent_commands`: id, agent id, type, text, who sent it, created, expires, acknowledged, and the result.
- `events` gains `agent_id`, `agent_event_id`, `claimed_ts`, `received_ts`, `late` and `doubtful`, with a unique
  index on `(agent_id, agent_event_id)`. Existing databases get the columns at start-up.
- Every agent event, command and check-in carries its PC's id, so hubs with several PCs (and later children with
  several devices) need no rework.

### Secrets in logs

Pairing codes, tokens and the private key are never logged, including in error replies and tracebacks. Tokens
travel only in headers, and paths hold only command ids.

## Consequences

- **The data folder now holds the hub's identity.** If it is lost, every PC has to pair again, so it must be backed
  up.
- Trusting the first hub reached means that someone impersonating the hub on the home network at the moment of
  pairing could capture the PC. The fingerprint in Settings leaves room for a later check in the installer.
- The hub runs two servers in one process (`app/serve.py`). If the agent port can't open, the web app and monitor
  keep running and admins see a problem: a broken agent port never stops enforcement.
- The API is versioned (`/v1`). #16–#18 may add fields, and agents must ignore fields they don't know.
