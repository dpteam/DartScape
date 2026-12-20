# DartScape — architecture

## Assembly layout

```
DartScape.Core      protocol, crypto, cache, logging, config, runtime supervision
DartScape.Game      world simulation, entities, skills, combat, definitions, storage
DartScape.Web       HTTP server, public API, admin API, static assets
DartScape.Relay     NAT-hairpin TCP relay
DartScape.Server    entry point: wires the above together, owns the socket and tick loop
DartScape.Client    software renderer, cache reader, protocol client
DartScape.Launcher  MSHTML shell, server browser, settings
```

The dependency graph is a strict DAG. `Game` depends on `Core`; `Web` and
`Server` depend on `Game`; `Client` depends only on `Core`. The server hosts the
web service and the relay in-process, which is why they can read live world state
without an IPC protocol.

`Core.Protocol.Protocol` holds the opcode table and is referenced by both the
server and the client, so an opcode cannot be changed on one side only.

## Threading

There are four kinds of thread:

| Thread | Owns | Never touches |
|---|---|---|
| Tick loop | all world state | blocking disk I/O |
| Connection threads | one socket each | world state |
| HTTP worker threads | one request each | world state |
| Console thread | stdin | world state |

World state has **one writer**, and it is enforced for every mutator, not just
packets. Connection, HTTP and console threads hand work to the tick loop through
`World.Enqueue`, which is a `ConcurrentQueue<Action>` drained at the top of each
tick with a per-tick budget. Login (`AddPlayer`, clearing the view, setting
RegionLoaded), logout (`RemovePlayer`), duplicate-login eviction, console commands
and targeted actions all go through the tick. When a caller needs the result —
login waiting to know whether it was accepted, a console command waiting for its
output — it uses `World.RunOnTick`, which enqueues the action and waits on a
`ManualResetEventSlim` with a timeout; the tick never waits on the caller.
Calling `RunOnTick` while already on the tick thread runs inline to avoid
self-deadlock.

Blocking disk I/O stays off the tick. A closed session's player is detached on
the tick and the save runs on the session thread; a close initiated from inside
the tick (kick, duplicate login, malformed packet) hands the save to the thread
pool. `GameSession.Close` is gated by `Interlocked.CompareExchange`, so concurrent
tick-side and session-side closes cannot double-save or double-remove.

Shutdown stops the listener and services, stops and joins the tick thread, then
saves every player from `Store.SaveAll(World)` before disconnecting sessions.
The console thread is joined too; if it is blocked in `Console.ReadLine` its
commands are already tick-queued and refused once the tick has stopped.

The only shared mutable structure outside the queue is the ground item table,
which is guarded by a lock because the web layer reads it for statistics.

## The tick

600 ms, matching the original game. Per tick:

1. drain the input queue (bounded, so a flood cannot stall the world)
2. players: death, regeneration, movement, combat, level-up dialogues
3. NPCs: respawn, combat, wandering
4. ground items: decay
5. send player and NPC update packets

Fault isolation is per phase and per entity: each phase has its own try/catch,
and each player and NPC is ticked inside its own try/catch, so one broken player
or NPC cannot skip the rest of the tick or the outgoing updates. Only a fault
that repeats does the supervisor give up.

Each player's movement and pathfinding uses its own lazy 104x104 collision
window, so another player moving far away cannot invalidate an in-flight walk.
The shared `World.Collision`/`Paths` window remains for explicit rebuilds, tests
and NPC movement validation.

## Update protocol

The client is a strict bit-stream reader, so the encoders mirror the client's
decoders exactly. Two rules keep that tractable:

* **The local entity list only ever appends.** The protocol can remove entities
  from the tail only; removing one from the middle shifts every subsequent index
  and the client attributes movement to the wrong entity. When that happens the
  whole list is resynchronised instead of patched.
* **An update block is written only for an entity the client was told to expect.**
  Writing a block for anything else desynchronises the packet.

`UpdateEncoder` and `PacketDecoder` are deliberately written as a matched pair
with mirrored comments; a change to one without the other is a bug.

### Deviation from stock 317

Framing is `[opcode][length:2][payload]`, with the opcode XORed against the
session's ISAAC stream. Stock 317 uses a fixed size table instead. The reason is
that a size table silently desynchronises a connection the moment one side adds a
packet, and the failure mode is "the client misplaces every entity", not an
error. An explicit length costs two bytes and cannot desync.

The login handshake keeps the stock shape — 2-byte preamble, server seed, RSA
block carrying the ISAAC seed — with one addition: the server's public modulus
travels in the greeting, so the login key can be rotated without shipping a new
client.

## Rendering

The client is a software renderer: everything is drawn into an `int[]` and
blitted once per frame with a single `LockBits` copy. No OpenGL, no Direct3D, no
shader compilation, nothing that can fail on an XP-era driver.

The world view is a top-down tile grid with billboarded humanoids. That is a
deliberate simplification of the original's 3D scene and it is honest about it:
terrain colour comes from a deterministic hash of the tile coordinate (so it is
stable and the minimap agrees with the world), and avatars are stylised
silhouettes carrying the information a player actually needs — who, friend or
foe, what they are wearing.

## Persistence

One INI file per account and one per character, written atomically: the complete
temporary file is written and its `Save()` result checked, then `File.Replace`
swaps it in. A failed save or a power cut leaves the previous good file intact;
the temporary file is removed on failure and the old file is never deleted first.

An existing file that cannot be read is distinguished from a missing one. Login
refuses an unreadable account or character rather than loading empty defaults
that the next logout would persist over the real character. Character names map
to file names injectively — letters, digits and `_` stay as they are, other
characters are escaped as `~` plus their hex digits — so "dart power",
"dart-power" and "dart_power" no longer collide on one file.

Persisted character fields: position (x, y, plane), appearance (gender, head icon,
twelve parts), movement (run flag, energy), all skill experience, current
hitpoints, and the inventory, equipment and bank containers. Everything else is
session state. A saved character logs in at its saved position and current
hitpoints; only a genuinely new character starts at the configured start point.

Passwords are PBKDF2-HMAC-SHA256 with a per-account salt. A database would be
better at ten thousand accounts and considerably worse at ten, and this project
is one world on one machine.

## Fault tolerance

Three layers, each with a different scope:

1. **Inside a tick** — a faulting queued action is logged and skipped.
2. **Inside a component** — `ComponentSupervisor` restarts a failed long-running
   unit with exponential back-off, resetting the counter after a period of stable
   uptime so a rare crash never escalates.
3. **Inside a process** — `ProcessWatchdog` relaunches a dead child, with a
   rate limit so a permanently broken build cannot spin forever.

Nothing degrades silently: every layer logs, and the log file is the first thing
to read when something is wrong.

## Logging

`Log` is a front end over `System.Diagnostics.Trace`, with a `FileTraceListener`
registered **in code** — there is no `App.config`, because on an XP box the
config file is the first thing to get lost or hand-edited into an unparseable
state.

Files are `logs\<role>_<yyyyMMdd_HHmmss>.log`. Writing happens on a background
thread fed by a bounded queue, so a stalled disk drops entries instead of
stalling a tick. A ring buffer of recent records backs the admin panel's log
tail, so it does not need to read files.

## Web

`HttpServer` is a hand-written HTTP/1.1 server over `TcpListener`.
`HttpListener` was rejected for two concrete reasons: it needs a URL reservation
(administrator rights) for anything but localhost, and its behaviour behind a
proxy differs between Windows versions.

Two ports, one process:

* **43595** — public status site and public JSON API.
* **43596** — admin panel and admin API, LAN only.

Admin routes answer `404 unknown-endpoint` on the public port — not `403`. A 403
confirms the surface exists; a 404 makes it indistinguishable from a typo.

## Security posture

The threat model is a hobby server on a home connection, and the measures are
sized to it:

* passwords: PBKDF2-HMAC-SHA256, 12000 iterations, per-account salt
* admin: bearer token, constant-time comparison, per-address lockout after 10
  failures, private-address-only gating
* proxy headers: honoured only from configured trusted proxies, walked right to
  left for the first untrusted hop
* paths: normalised, percent-decoded, and re-verified against the document root
* responses: CSP pinning scripts to `self`, `nosniff`, `SAMEORIGIN`

Not implemented, and deliberately: TLS (the reverse proxy terminates it), account
recovery (out of scope), and any form of telemetry.
