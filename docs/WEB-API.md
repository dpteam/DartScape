# DartScape — Web API contract

This document is the contract between the DartScape services and the browser
assets in `src/DartScape.Web/public`. Everything here is served by
`src/DartScape.Web` (hosted in-process by `DartScape.Server`); items marked
planned are not implemented yet, and the front-end must not depend on anything
that is not listed.

## Services and ports

All four listeners run in-process inside the single `DartScape.Server` process:
`WebHost` serves the public site and the admin panel on two ports, and
`RelayServer` serves the relay on a third. There are no separate
`DartScape.Web --admin` or `DartScape.Relay` processes.

| Listener | Default port | Bind | Exposed to the internet | Purpose |
|---|---|---|---|---|
| `DartScape.Server` game listener | 43594 | `0.0.0.0` | yes (TCP) | Game protocol |
| `DartScape.Server` public web listener | 43595 | `0.0.0.0` | yes, via Nginx Proxy Manager | Public status site + JSON API |
| `DartScape.Server` admin listener | 43596 | `0.0.0.0` | **no** — LAN only | Admin panel + admin API |
| `DartScape.Server` relay listener | 43597 | `0.0.0.0` | **no** — LAN only | NAT-hairpin byte relay (listening, not wired into login) |

The public site is served at `https://rune.dartpower.xyz/`. Nginx Proxy Manager
terminates TLS and forwards to `127.0.0.1:43595`. Only 43594 is forwarded on the
router; see `docs/DEPLOYMENT.md`.

Because the site may be mounted at a sub-path, **every URL in the front-end must
be relative** (`api/status`, not `/api/status`).

## Conventions

* All responses are `application/json; charset=utf-8`.
* All timestamps are Unix seconds (integers).
* Errors use `{"ok":false,"error":"code","message":"human text"}` with a non-200
  status. Error codes are lowercase-hyphenated: `unknown-endpoint`,
  `bad-request`, `unauthorized`, `forbidden`, `rate-limited`, `not-found`,
  `world-timeout`, `command-failed`.
* Success responses always include `"ok":true`.
* The API never returns a player's IP address, session id or password hash.
  (The admin API's `players` list is the one exception: it shows the session's
  socket address to an authenticated operator on the LAN only.)
* Public endpoints are read-only. Anything other than `GET` or `HEAD` on
  `api/*` returns `405 bad-request` with `Allow: GET, HEAD`.
* Malformed HTTP is rejected before routing: missing `Content-Length` on a
  body-bearing method → `411`, oversized body → `413`, duplicate or malformed
  `Content-Length`, `Content-Length` together with `Transfer-Encoding`, or a
  `Transfer-Encoding` other than exactly `chunked` → `400`, oversized header
  block → `431`, oversized request line → `414`. Every one of these closes the
  connection; none of them leave unread body bytes on a keep-alive socket.
* `HEAD` returns the same headers as `GET`, including the real
  `Content-Length`, and no body.
* Public `api/*` calls are rate-limited per client address: 60 requests per
  rolling 10-second window, then `429 rate-limited` with `Retry-After`. The
  client address is the socket peer unless it is a configured trusted proxy
  (loopback by default, `[web] trustedProxies`).

## Public API (port 43595)

### `GET api/health`

Cheap liveness probe for Nginx Proxy Manager / uptime monitors.

```json
{ "ok": true, "name": "DartScape", "version": "0.1.0", "role": "public", "uptimeSec": 12873 }
```

### `GET api/status`

Everything the status page renders in one call. Polled every 2–15 s.

```json
{
  "ok": true,
  "name": "DartScape",
  "version": "0.1.0",
  "revision": 317,
  "startedAt": 1763000000,
  "uptimeSec": 12873,
  "world": {
    "name": "DartScape",
    "region": "EU",
    "members": false,
    "playersOnline": 12,
    "playersMax": 2000,
    "accountsTotal": 481,
    "ticksPerSecond": 1.666,
    "averageTickMs": 41.2
  },
  "server": {
    "online": true,
    "gamePort": 43594,
    "webPort": 43595,
    "relayPort": 43597,
    "relayOnline": true,
    "publicAddress": "rune.dartpower.xyz",
    "lastRestartReason": "clean shutdown at 2026-12-19 23:10:04 UTC"
  },
  "players": [
    { "name": "Dart", "combat": 42, "totalLevel": 613, "world": 1, "privilege": 2 }
  ],
  "skillTotals": [
    { "skill": "Attack", "total": 812 }
  ],
  "events": [
    { "seq": 41, "at": 1763012345, "kind": "levelup", "text": "Dart reached level 40 Woodcutting" }
  ],
  "recentLogins": 3
}
```

`players` is capped at 50 entries, ordered by combat level descending. When
nobody is online it is an empty array, never `null`.

`events` is a rolling list of the last 20 world events, oldest first. `seq` is
monotonic — the front-end appends only entries with `seq` greater than the last
one it rendered.

`recentLogins` counts `login` events in the rolling event feed (at most the last
100 world events). It was previously named `logins24h`, which claimed a 24-hour
window the number never had; a real 24-hour counter is a pipeline item.

`server.relayOnline` is the live state of the relay listener, not the
`relay.enabled` config flag: it is `true` only while the relay socket is
actually bound and accepting.

`server.lastRestartReason` is derived from a marker file the server writes on a
clean shutdown (`<dataDir>/last-shutdown.txt`). On the next start the marker is
read and removed: a present marker becomes `clean shutdown at <UTC time>`; an
absent marker means the previous process did not stop cleanly (first start,
crash, or watchdog restart): `previous process did not shut down cleanly (first
start, crash or watchdog restart)`. If the marker cannot be read the value is
`unknown`; if it cannot be written the next start reports the unclean-stop
message.

### `GET api/worlds`

World list for the launcher's server picker.

```json
{
  "ok": true,
  "worlds": [
    { "id": 1, "name": "DartScape", "address": "rune.dartpower.xyz", "port": 43594,
      "players": 12, "max": 2000, "members": false, "region": "EU",
      "online": true, "pingMs": 42 }
  ]
}
```

`pingMs` is currently always `0`: the server cannot measure a client's round-trip
time, and the launcher does not fill it in yet.

### `GET api/hiscore?skill=woodcutting&limit=25`

Top players for one skill. `skill` is a lowercase skill name; `limit` is clamped
to 1..100. Unknown skill returns `bad-request`. Only currently online players
are ranked; persistent hiscores are a pipeline item.

```json
{
  "ok": true,
  "skill": "woodcutting",
  "entries": [
    { "rank": 1, "name": "Dart", "level": 99, "xp": 13034431 }
  ]
}
```

### `GET api/news`

News items from `data/news.json` on the server. The file must be a JSON array of
objects; it is validated (malformed JSON, a non-array, or a non-object element
makes the endpoint answer with an empty `items` array and log a warning) and
sorted **newest first** by `at` descending, with file order as tie-break. Items
missing a numeric `at` sort last. The parsed list is cached and only re-read
when the file's timestamp or length changes, so polling does not touch the disk
every request.

```json
{
  "ok": true,
  "items": [
    { "id": "2026-11-13-launch", "at": 1763000000, "title": "DartScape is live",
      "body": "The world is open. Have fun.", "author": "DartPower" }
  ]
}
```

## Admin API (port 43596)

The admin surface exists **only** on the admin port. On the public port every
`api/admin/*` path answers `404 unknown-endpoint`, so its shape is not
discoverable.

### Authentication

The admin token lives in `server-config.ini` as `[admin] token` on first start. The
browser sends it as:

```
Authorization: Bearer <token>
```

The token is written to the server console only (`Console.WriteLine`), never
through `Log.Info`, so it does not appear in the log file or the admin log ring
buffer.

A missing or wrong token returns `401 unauthorized`. Ten failed attempts from
one address within five minutes block that address for five minutes: the 10th
failure itself is still answered `401`, and from the 11th request onward the
answer is `429 rate-limited`. A successful login clears the failure count. The
lockout table is pruned as records expire and is capped at 1024 addresses.

Additionally, if `[admin] privateOnly = true`, requests from non-private
addresses are refused with `403 forbidden` before authentication is even
attempted. "Private" means RFC1918, loopback or link-local; unspecified
(`0.0.0.0`) and carrier-grade NAT (`100.64.0.0/10`) are not private.

Forwarded headers (`X-Forwarded-For`, `X-Real-IP`) are **never** honoured on the
admin port. Nothing sits in front of it, so the socket peer address is always
the client address. On the public port they are honoured only when the socket
peer is listed in `[web] trustedProxies` (loopback by default).

The admin surface sends a stricter CSP than the public site: no `cdnjs.cloudflare.com`
allowance for styles or fonts, plus `object-src 'none'` and `frame-ancestors 'self'`.

### `GET api/admin/overview`

```json
{
  "ok": true,
  "server": { "online": true, "uptimeSec": 12873, "tickRate": 1.666, "averageTickMs": 41.2,
              "memoryMb": 84.3, "threads": 19, "gcCollections": 41 },
  "world":  { "playersOnline": 12, "playersMax": 2000, "npcs": 3801, "groundItems": 214,
              "accountsTotal": 481 },
  "process": { "pid": 5312, "startedAt": 1763000000, "restarts": 0,
               "lastError": null, "logFile": "logs/server_20261113_101500.log" }
}
```

`process.restarts` is currently always `0`; it is a reserved field for a
future persisted restart counter, not a live count.

### `GET api/admin/players`

```json
{
  "ok": true,
  "players": [
    { "name": "Dart", "index": 1, "combat": 42, "totalLevel": 613,
      "x": 3222, "y": 3218, "plane": 0, "sessionSec": 812,
      "address": "192.168.1.42", "privilege": 2, "idleSec": 4 }
  ]
}
```

`address` is the IP address (no port) of the game socket the player's session
arrived on, captured at login. It is the raw TCP peer — never a forwarded
header — and is an empty string for players not attached to a session. It is
available only here, on the authenticated admin port; the public API never
exposes it. The admin panel's player filter matches on it.

### `POST api/admin/kick`

Body: `{"name":"Dart","reason":"AFK"}`. Returns `{"ok":true}` or
`404 not-found` when the player is not online.

### `POST api/admin/broadcast`

Body: `{"text":"Server restarting in 5 minutes"}`. Runs the broadcast on the
world tick (the same `World.RunOnTick` path the console uses) and waits up to
3 seconds, so the response reports what was actually delivered:

```json
{ "ok": true, "delivered": 12 }
```

If the world tick does not run it within 3 seconds the response is
`503 world-timeout`; in that case the message is still in the world queue and
may be delivered on a later tick.

### `POST api/admin/command`

Body: `{"text":"::item 995 1000 Dart"}`. Runs a server console command through
the same dispatcher the console uses, on the world tick, waiting up to 3 seconds.

* Success: `200 {"ok":true,"output":["Gave 1000 coins to Dart."]}`.
* The command was not recognised or could not run:
  `422 {"ok":false,"error":"command-failed","message":"...","output":[...]}`
  (the output lines are included when there are any).
* The tick did not run it within 3 seconds:
  `503 {"ok":false,"error":"world-timeout","message":"..."}`. The queued
  closure is not cancelled — the world queue has no removal — so the command
  may still run on a later tick without the operator seeing a result.
* A handler error: `500 internal-error`.

### `GET api/admin/logs?since=0&limit=200`

Tails the in-memory log ring buffer.

```json
{
  "ok": true,
  "nextSince": 812,
  "lines": [
    { "seq": 811, "at": 1763012345, "level": "info", "category": "Login", "text": "Dart logged in" }
  ]
}
```

### `GET api/admin/config`

Returns the effective configuration with secrets redacted.

```json
{
  "ok": true,
  "sections": [
    { "name": "server", "entries": [ { "key": "port", "value": "43594" } ] }
  ]
}
```

## Static assets

Served from `src/DartScape.Web/public` on the public port and from
`src/DartScape.Web/admin` on the admin port.

| Path | Behaviour |
|---|---|
| `/` | `index.html` |
| `/assets/*` | Static files, `Cache-Control: public, max-age=300` |
| `/brand.css` | Generated from `server-config.ini [branding]`, `no-cache`; served on both ports and linked by both `index.html` shells |
| anything else | `404.html` with status 404 |

`brand.css` writes the custom properties both stylesheets read: `--accent`,
`--accent-text`, `--accent-soft`, `--chrome`, `--chrome-2`,
`--btn-primary-bg`, `--btn-primary-bg-2` from `branding.accent` /
`branding.accentDark`; `--bg` (with `--bg-grad: none`) from
`branding.background`; `--panel` from `branding.panel`. The last two are omitted
for the `oled` theme, which is defined as true black.

HTML/CSS/JS are served with `Cache-Control: no-cache, must-revalidate` so a
deploy can never leave a stale shell behind.

## Front-end constraints

The status site targets the browsers people actually have, which includes old
ones, and it must work when the page is served from a sub-path.

* ES5 only: no arrow functions, `let`/`const`, template literals, `Promise`,
  `fetch`, `classList.toggle(x, force)`. Use `XMLHttpRequest`.
* No build step, no bundler, no framework. Scripts load in dependency order with
  a `?v=` cache-buster.
* Icons: Font Awesome 6 from cdnjs is acceptable; the CSP allows exactly that
  origin. Everything must still render without it.
* CSS custom properties are fine (the *server* is the XP constraint, not the
  browser), but every theme must also degrade to a readable page.
* Themes: `light`, `dark`, `oled`. Selected via `<html data-theme="...">`,
  persisted in `localStorage` under `dartscape.theme`.
