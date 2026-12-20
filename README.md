<div align="center">

<img src="assets/icon/logo.png" width="128" alt="DartScape">

# DartScape

**A RuneScape-style world, built from scratch in C#, running on anything from Windows XP upwards.**

[![CI](https://github.com/dpteam/DartScape/actions/workflows/ci.yml/badge.svg)](https://github.com/dpteam/DartScape/actions/workflows/ci.yml)
[![.NET Framework 4.0](https://img.shields.io/badge/.NET%20Framework-4.0-512BD4)](https://dotnet.microsoft.com/)
[![No dependencies](https://img.shields.io/badge/dependencies-none-success)]()
[![Windows XP](https://img.shields.io/badge/Windows-XP%20SP3%2B-0078D6)]()

</div>

---

DartScape is a complete game: a server that simulates a world, a client that
renders it, and a launcher that gets you into it. It speaks a 317-derived
protocol, reads a real RuneScape cache, and runs on the oldest .NET Framework
that still exists.

No installer. No runtime downloads. No third-party libraries. No telemetry.
Drop the folder on a machine, run the exe, and you are in the world.

## What is in the box

| | |
|---|---|
| **Server** | 600 ms tick, players, NPCs, melee combat, 21 skills, items, ground items, commands, persistent characters |
| **Client** | Software renderer, real cache, interpolated movement, chat, sidebar interface, minimap |
| **Launcher** | MSHTML shell (works on XP), account form, server browser, three themes |
| **Web** | Public status site with live player list, plus a LAN-only admin panel |
| **Relay** | NAT-hairpin TCP relay. It listens on its own port but is not yet wired into the login path |

## Roadmap

Beyond the engine work in [docs/PIPELINE.md](docs/PIPELINE.md), the requested
features and their design are written down in
**[docs/REQUESTS.md](docs/REQUESTS.md)**:

The isometric heightfield renderer — diamond tiles, elevation, visible walls —
is implemented. The remaining requests are:

* **De-branding** — a neutral identity so a fork renames the project from config
  rather than by find-and-replace (the DPT_Social `[branding]` pattern).
* **Russian language** — interface, chat and cache strings, with the protocol
  implications spelled out.
* **Dark-humour content** — quests, examine text and NPC chatter with a tone brief.
* **Full account management** — edit characters, delete accounts, bans, mutes,
  live item and stat editing from the admin panel.
* **Maintenance mode** — a server state with a whitelist, a reopen countdown and
  honest messages in the client and launcher.
## Quick start

### Playing

```
client\DartScape.Launcher.exe
```

Type a name and a password — the account is created on first login — and press
**Play**.

In game:

* **Click** a tile, NPC, item or other player — the action under the cursor is
  shown in the top bar and next to the pointer, the tile is outlined green (or
  red when unreachable), the click leaves a marker and dots along the route, and
  the character walks/acts. Unreachable clicks get a red cross instead of silence.
* **Hold the left button** on the ground to steer: the character keeps walking
  towards the pointer until the button is released.
* **Right-click** opens the full context menu: every NPC option, Walk here,
  Examine, and Use/Drop for inventory items.
* **WASD** or the **arrow keys** walk relative to the screen and slide along
  walls when the direct step is blocked.
* **Q / E** or **middle-button drag** rotate the camera; it eases to the nearest
  45° detent when released. The **mouse wheel**, `±` in Options or clicking the
  zoom percentage change the zoom smoothly (70%–160%).
* **Run** is toggled with **R** or the run orb under the minimap, or held with
  **Shift**; the orb shows the run energy (the same drain and regen as the
  server).
* **Click the minimap** to walk there; clicking the **N** compass faces north.
* **Enter** opens chat, **F1–F6** switch sidebar tabs, and **Esc** opens the game
  menu (Resume, Options, Log out, Exit to desktop). The Options tab also holds
  zoom, Face north, Run, Show FPS and the control reference.

### Hosting

```
server\DartScape.Server.exe
```

First start writes `server-config.ini`, generates the login key, and prints an admin
token. Then:

```
tools\firewall.cmd
```

which opens exactly the ports the server needs and tells you what to put in
Nginx Proxy Manager. See [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md) for the full
walkthrough, including why the admin port must never be forwarded.

### Developing

```
build.cmd        # build everything, stage bin\, run the tests
run.cmd          # start the server from bin\
run.cmd client   # start the client
```

`build.cmd` produces a **ready-to-run instance in `bin\`**: assemblies, web
assets, the 317 cache, `server-config.ini` and `client-config.ini`, and the
`data\`, `logs\` and `keys\` folders. That folder *is* the development world —
start it, play in it, keep the characters between builds.

A rebuild never touches `server-config.ini`, `client-config.ini`, `data\`,
`keys\` or `logs\`, so the local world survives. The whole `bin\` tree is
gitignored: binaries, the cache copy and the live world never enter the
repository. Only `server-config.example.ini` and `client-config.example.ini`
are committed, as the documented templates.

```powershell
build.cmd -Clean        # wipe bin\ build output, keep the world
build.cmd -DebugBuild   # debug build
build.cmd -SkipTests    # build only
```

## Architecture

```
DartScape.Core      protocol · crypto · cache · logging · config · supervision
DartScape.Game      world · entities · skills · combat · definitions · storage
DartScape.Web       HTTP server · public API · admin API · static assets
DartScape.Relay     NAT-hairpin TCP relay (listening, not wired into login)
DartScape.Server    entry point · socket · tick loop
DartScape.Client    renderer · cache reader · protocol client
DartScape.Launcher  MSHTML shell · server browser
```

One writer for world state, three kinds of thread, and a queue between them. That
single rule is why the game logic contains no locks.
[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) explains it, along with the update
protocol, the persistence model and the security posture.

## Design decisions worth knowing

**No third-party libraries.** Not as a purity exercise — because every dependency
is a thing that can fail to load on a fifteen-year-old machine, and because a
game server should be something you can read end to end.

**Logging through `Trace`, configured in code.** No `App.config`. On an XP box
the config file is the first thing to get lost or hand-edited into an
unparseable state, and then you have no logs *and* no idea why.

**Software rendering.** No OpenGL, no Direct3D, no shader compilation. One
`int[]`, one blit per frame, works on any driver ever shipped.

**A hand-written HTTP server.** `HttpListener` needs an administrator URL
reservation and behaves differently behind a proxy on different Windows
versions. A few hundred lines over `TcpListener` behaves identically everywhere.

**Boring persistence.** One INI file per character, written to a temporary file
then renamed. A power cut leaves the previous good file intact.

**Explicit packet lengths.** Stock 317 uses a fixed size table, which
desynchronises a connection the moment one side adds a packet — and the failure
looks like "every entity is in the wrong place", not like an error. Two length
bytes cost nothing.

## Windows XP compatibility

The project targets .NET Framework 4.0, the last runtime that supports XP SP3,
and enforces the constraints in CI:

```
tools\check-xp.ps1
```

It parses PE headers to confirm every executable declares subsystem 5.01, checks
each `.config` names v4.0, audits every `DllImport` library against an allowlist
of DLLs that exist on XP (and checks that known post-XP imports are guarded), and
greps the source for about a dozen forbidden patterns such as `System.Text.Json`,
`HttpClient` and `Span<T>`. The grep pass is a heuristic: it catches common
post-4.0 APIs and C# 6+ syntax, not every API that is missing from .NET 4.0.

The launcher uses MSHTML, because WebView2 has no XP build and bundling Chromium
would multiply the download by thirty. Its interface is ES3/ES5 CSS 2.1, which
is what the engine that ships with Windows actually understands.

## Testing

```
dotnet build DartScape.slnx -c Release
tests\DartScape.Tests\bin\Release\net40\DartScape.Tests.exe --cache assets\cache317
```

343 tests, no test framework — the harness is a hundred lines and runs on 4.0.
326 run without any arguments, 12 need the cache (`--cache assets\cache317`) and
5 need a running server (`--live 127.0.0.1:43594`). They cover the wire format,
the crypto, the cache, the game model, the client control controllers and the
infrastructure. The cache tests run against the real 11 MB cache in the
repository, which is what caught the length-table index format, the
newline-terminated definition strings and the headerless bzip2 framing.

### Offline render fixtures

The client can draw one synthetic frame to a PNG and exit, with no server and no
display. Set `DARTSCAPE_SHOT=<file.png>` and run `DartScape.Client.exe --cache
assets\cache317`; optional switches: `DARTSCAPE_AT=x,y`, `DARTSCAPE_ANGLE` in
degrees, `DARTSCAPE_ZOOM`, `DARTSCAPE_ACTION`, `DARTSCAPE_UI` (`options`,
`pause`, `menu`, `login`), `DARTSCAPE_OVERLAY` (`hover`, `path`, `marker`,
`blocked`, `entity`), and `DARTSCAPE_POSE` (`walk`, `run`) with
`DARTSCAPE_INTERP` for the walk-cycle phase.

## The pipeline

What is done, what is missing, and in what order it should be built:
**[docs/PIPELINE.md](docs/PIPELINE.md)**.

The short version: collision, pathfinding and the real cache landscape are
ported; what remains is object interaction, then the interface system, then the
3D scene. Combat is melee only and NPC stats are derived from combat level
because the cache does not carry them. The world's landscape is loaded from the
cache; the procedural heightfield is only the fallback when there is no cache.
All of that is written down there instead of being left for you to discover.

## Repository layout

```
bin/            the live development instance (gitignored)
src/            the seven assemblies
tests/          the test runner
tools/          build checks, packaging, firewall, icon generation
docs/           architecture, deployment, pipeline, porting, requests, web API
assets/         logo, icons, and the 317 cache
server-config.example.ini  documented server config template
client-config.example.ini  documented client config template
build.cmd       build everything and stage bin\
run.cmd         start the server, client or launcher from bin\
```

`refs/` holds the upstream reference implementations that were studied to build
this; it is excluded from version control and from every package.

`bin/` is the working world. It holds binaries, a cache copy,
`server-config.ini` with the admin token, `client-config.ini`, the RSA key, and
every account and character. None of it is in git — which is the point: a
`git clean -xdf` cannot delete your test world, because it was never tracked in
the first place.

## Licence and attribution

DartScape is an independent hobby project. It is **not affiliated with Jagex
Ltd.** RuneScape is a trademark of Jagex Ltd.

The protocol shape and the cache format are the work of Jagex; this is a
clean-room reimplementation of a client and server that speak them. No Jagex
code, artwork or audio is redistributed — the cache is read from the copy you
supply.
